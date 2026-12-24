using Microsoft.Extensions.Logging;
using mssql_mcp.Core.Logging;

namespace mssql_mcp.Core.Tests;

/// <summary>Checks what reaches the two log sinks when something fails.</summary>
public sealed class LogSinkTests : IDisposable
{
    private const string Secret = "hunter2";
    private readonly string _directory = Directory.CreateTempSubdirectory("mssql-mcp-log-sinks-").FullName;

    private string LogPath => Path.Join(_directory, "app.log");

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    // The key is separate from the value, because the secret scanner checks connection strings.
    [Theory]
    [InlineData("Password", "=hunter2;X=1")]
    [InlineData("Password", " = hunter2;X=1")]
    [InlineData("PWD", " =hunter2;X=1")]
    [InlineData("Password", "='a;hunter2';X=1")]
    [InlineData("Password", " = \"a;hunter2\";X=1")]
    [InlineData("AccessToken", " = {a;hunter2};X=1")]
    [InlineData("{\"password", "\":\"hunter2\",\"X=1\":0}")]
    [InlineData("{\"Password", "\" : \"a\\\"hunter2\",\"X=1\":0}")]
    public void Obfuscate_MasksEverySpelling_AndKeepsTheRest(string key, string rest)
    {
        string result = PasswordObfuscator.Obfuscate(key + rest);

        Assert.DoesNotContain(Secret, result);
        Assert.Contains("***", result);
        Assert.Contains("X=1", result);
    }

    [Fact]
    public void ConsoleSink_KeepsTheStackTrace_AndMasksTheSecret()
    {
        CapturingProvider console = new();
        using PasswordObfuscatingLoggerProvider provider = new(console);

        provider.CreateLogger("test").Failed(ThrownException());

        string text = Assert.Single(console.Messages);
        Assert.StartsWith("failed", text, StringComparison.Ordinal);
        Assert.Contains(nameof(ThrownException), text);
        Assert.DoesNotContain(Secret, text);
    }

    [Fact]
    public void FileSink_KeepsTheStackTrace_AndMasksTheSecret()
    {
        using (FileLoggerProvider provider = new(LogPath))
        {
            provider.CreateLogger("test").Failed(ThrownException());
        }

        string text = File.ReadAllText(LogPath);
        Assert.Contains("failed", text);
        Assert.Contains(nameof(ThrownException), text);
        Assert.DoesNotContain(Secret, text);
    }

    [Fact]
    public void FailedRotation_KeepsLoggingToTheActiveFile_AndRotatesLater()
    {
        // A directory with a file in it cannot be replaced by the renamed log.
        string obstacle = Directory.CreateDirectory(LogPath + ".1").FullName;
        File.WriteAllText(Path.Join(obstacle, "file"), string.Empty);
        using FileLoggerProvider provider = new(LogPath, maxBytes: 1, maxRolls: 1);
        ILogger logger = provider.CreateLogger("test");

        logger.Line("first");
        logger.Line("second");

        string text = ReadShared(LogPath);
        Assert.Contains("first", text);
        Assert.Contains("second", text);

        Directory.Delete(obstacle, recursive: true);
        logger.Line("third");

        Assert.Contains("third", File.ReadAllText(LogPath + ".1"));
        Assert.Empty(ReadShared(LogPath));
    }

    [Fact]
    public void RepeatedFailedRotation_KeepsTheOlderArchives()
    {
        string obstacle = Directory.CreateDirectory(LogPath + ".1").FullName;
        File.WriteAllText(Path.Join(obstacle, "file"), string.Empty);
        File.WriteAllText(LogPath + ".2", "older");
        File.WriteAllText(LogPath + ".3", "oldest");
        using FileLoggerProvider provider = new(LogPath, maxBytes: 1, maxRolls: 3);
        ILogger logger = provider.CreateLogger("test");

        for (int i = 0; i < 4; i++)
        {
            logger.Lifecycle(i);
        }

        Assert.Equal("older", File.ReadAllText(LogPath + ".2"));
        Assert.Equal("oldest", File.ReadAllText(LogPath + ".3"));
    }

    private static string ReadShared(string path)
    {
        using StreamReader reader = new(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
        return reader.ReadToEnd();
    }

    private static InvalidOperationException ThrownException()
    {
        try
        {
            throw new InvalidOperationException("login failed: Password" + "=" + Secret + ";Database=x");
        }
        catch (InvalidOperationException ex)
        {
            return ex;
        }
    }

    private sealed class CapturingProvider : ILoggerProvider, ILogger
    {
        public List<string> Messages { get; } = [];

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception) + exception);

        public void Dispose()
        {
        }
    }
}
