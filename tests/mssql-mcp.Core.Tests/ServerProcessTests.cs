using System.Diagnostics;
using System.Text.Json;

namespace mssql_mcp.Core.Tests;

/// <summary>
/// Starts the built server as a real process and checks exit codes and output streams.
/// No SQL Server is needed: the connection string points at a closed port.
/// </summary>
public class ServerProcessTests
{
    private const string Secret = "hunter2";

    // The secret scanner accepts only the placeholder in a connection string.
    private static readonly string ConnectionString =
        "Server=127.0.0.1,1;User Id=u;Password=***;Encrypt=false;Connect Timeout=1".Replace("***", Secret, StringComparison.Ordinal);

    private const string InitializeRequest =
        """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"test","version":"1"}}}""";

    public static bool IsUnix => !OperatingSystem.IsWindows();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static string ServerPath
    {
        get
        {
            // tests/<project>/bin/<configuration>/<framework> -> src/mssql-mcp/bin/<configuration>/<framework>
            DirectoryInfo framework = new(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory));
            DirectoryInfo configuration = framework.Parent!;
            string root = configuration.Parent!.Parent!.Parent!.Parent!.FullName;
            return Path.Join(root, "src", "mssql-mcp", "bin", configuration.Name, Path.Join(framework.Name, "mssql-mcp.dll"));
        }
    }

    private static ProcessStartInfo StartInfo(string fileName, string[] args, params (string Name, string Value)[] env)
    {
        ProcessStartInfo info = new(fileName, args)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (string name in info.Environment.Keys.Where(key => key.StartsWith("MSSQL_", StringComparison.OrdinalIgnoreCase)).ToArray())
        {
            info.Environment.Remove(name);
        }
        info.Environment["MSSQL_CONNECTION_STRING"] = ConnectionString;
        foreach ((string name, string value) in env)
        {
            info.Environment[name] = value;
        }
        return info;
    }

    private static ProcessStartInfo Server(string[] args, params (string Name, string Value)[] env) =>
        StartInfo("dotnet", [ServerPath, .. args], env);

    /// <summary>Runs until exit with an empty standard input.</summary>
    private static async Task<(int ExitCode, string Output, string Error)> RunAsync(ProcessStartInfo info)
    {
        using RunningProcess server = new(info);
        server.Process.StandardInput.Close();
        return await server.WaitAsync();
    }

    private static void AssertStartupFailure((int ExitCode, string Output, string Error) result)
    {
        Assert.Equal(1, result.ExitCode);
        Assert.StartsWith("[startup] ", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("   at ", result.Error);
        Assert.DoesNotContain(Secret, result.Error);
        Assert.Empty(result.Output);
    }

    [Fact]
    public async Task EndOfInput_ExitsZero()
    {
        (int exitCode, string output, _) = await RunAsync(Server([]));

        Assert.Equal(0, exitCode);
        Assert.Empty(output);
    }

    [Fact(Skip = "Needs a POSIX shell.", SkipUnless = nameof(IsUnix))]
    public async Task UnreadableStandardInput_ReportsTheFailureAndExitsOne()
    {
        (int exitCode, string output, string error) = await RunAsync(
            StartInfo("/bin/sh", ["-c", "exec dotnet \"$0\" < /", ServerPath]));

        Assert.Equal(1, exitCode);
        Assert.DoesNotContain("Unhandled exception", error);
        // A crash dump starts its frames in column 3; the console logger indents a logged trace by 6 more.
        Assert.DoesNotContain(error.Split('\n'), line => line.StartsWith("   at ", StringComparison.Ordinal));
        Assert.Single(error.Split('\n'), line => line.StartsWith("mssql-mcp: ", StringComparison.Ordinal));
        Assert.Empty(output);
    }

    [Theory(Skip = "Needs POSIX signals.", SkipUnless = nameof(IsUnix))]
    [InlineData("TERM")]
    [InlineData("INT")]
    public async Task Signal_StopsTheServerWithExitZero(string signal)
    {
        using RunningProcess server = new(Server([]));
        await server.RequestAsync(InitializeRequest);

        using Process kill = Process.Start("/bin/sh", ["-c", $"kill -{signal} {server.Process.Id}"]);
        await kill.WaitForExitAsync(Token);
        (int exitCode, _, string error) = await server.WaitAsync();

        Assert.Equal(0, exitCode);
        Assert.DoesNotContain("mssql-mcp: ", error);
    }

    [Theory]
    [InlineData("missing/server.log")]
    [InlineData("../server.log")]
    [InlineData("")]
    public async Task UnusableLogFile_FailsWithStartupMessage(string relativePath)
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("mssql-mcp-");
        try
        {
            // The empty case names the directory itself, which cannot be opened as a file.
            string path = Path.Join(directory.FullName, relativePath);

            (int ExitCode, string Output, string Error) result = await RunAsync(Server([], ("MSSQL_LOG_FILE", path)));

            AssertStartupFailure(result);
            Assert.Contains("MSSQL_LOG_FILE", result.Error);
            Assert.Contains(path, result.Error);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ValueFlagWithoutValue_StartsWithAWarning()
    {
        (int exitCode, string output, string error) = await RunAsync(Server(["--access-mode"]));

        Assert.Equal(0, exitCode);
        Assert.StartsWith("[startup] --access-mode has no value", error, StringComparison.Ordinal);
        Assert.Empty(output);
    }

    [Fact]
    public async Task Validate_ReportsAnInvalidLogLevelLikeANormalStart()
    {
        (int ExitCode, string Output, string Error) start = await RunAsync(Server(["--log-level", "bogus"]));
        (int ExitCode, string Output, string Error) validate = await RunAsync(Server(["--log-level", "bogus", "--validate"]));

        AssertStartupFailure(start);
        Assert.Equal(start, validate);
    }

    [Fact]
    public async Task EntraAuthentication_FailsWithStartupMessage()
    {
        (int ExitCode, string Output, string Error) result = await RunAsync(Server(
            [], ("MSSQL_CONNECTION_STRING", "Server=127.0.0.1,1;Authentication=Active Directory Default")));

        AssertStartupFailure(result);
    }

    [Theory]
    [InlineData("--version", "mssql-mcp ")]
    [InlineData("--help", "Usage: mssql-mcp ")]
    public async Task InformationFlag_PrintsToStandardOutput(string flag, string expected)
    {
        (int exitCode, string output, string error) = await RunAsync(Server([flag]));

        Assert.Equal(0, exitCode);
        Assert.StartsWith(expected, output, StringComparison.Ordinal);
        Assert.Empty(error);
    }

    [Fact]
    public async Task ConsoleWriteLine_DoesNotReachTheProtocolStream()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("mssql-mcp-");
        try
        {
            string trigger = Path.Join(directory.FullName, "trigger");
            using RunningProcess server = new(Server(
                [],
                ("DOTNET_STARTUP_HOOKS", typeof(StartupHook).Assembly.Location),
                (StartupHook.TriggerVariable, trigger)));
            string initialized = await server.RequestAsync(InitializeRequest);

            await File.WriteAllTextAsync(trigger, "", Token);
            while (!File.Exists(trigger + StartupHook.DoneSuffix))
            {
                await Task.Delay(20, server.Timeout);
            }
            await server.Process.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
            string next = await server.RequestAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");
            server.Process.StandardInput.Close();
            (int exitCode, string rest, string error) = await server.WaitAsync();

            Assert.DoesNotContain(StartupHook.StrayText, next + rest);
            Assert.Equal(1, ResponseId(initialized));
            Assert.Equal(2, ResponseId(next));
            Assert.Contains(StartupHook.StrayText, error);
            Assert.Equal(0, exitCode);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static int ResponseId(string line)
    {
        using JsonDocument response = JsonDocument.Parse(line);
        Assert.True(response.RootElement.TryGetProperty("result", out _));
        return response.RootElement.GetProperty("id").GetInt32();
    }

    private sealed class RunningProcess : IDisposable
    {
        private readonly CancellationTokenSource _timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        private readonly Task<string> _error;

        internal RunningProcess(ProcessStartInfo info)
        {
            _timeout.CancelAfter(TimeSpan.FromSeconds(60));
            Process = Process.Start(info)!;
            _error = Process.StandardError.ReadToEndAsync(_timeout.Token);
        }

        internal Process Process { get; }

        internal CancellationToken Timeout => _timeout.Token;

        internal async Task<string> RequestAsync(string request)
        {
            await Process.StandardInput.WriteLineAsync(request.AsMemory(), Timeout);
            await Process.StandardInput.FlushAsync(Timeout);
            return await Process.StandardOutput.ReadLineAsync(Timeout) ?? "";
        }

        internal async Task<(int ExitCode, string Output, string Error)> WaitAsync()
        {
            string output = await Process.StandardOutput.ReadToEndAsync(Timeout);
            string error = await _error;
            await Process.WaitForExitAsync(Timeout);
            return (Process.ExitCode, output, error);
        }

        public void Dispose()
        {
            if (!Process.HasExited)
            {
                Process.Kill(entireProcessTree: true);
            }
            Process.Dispose();
            _timeout.Dispose();
        }
    }
}
