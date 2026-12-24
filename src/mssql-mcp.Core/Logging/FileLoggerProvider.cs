using System.Text;
using Microsoft.Extensions.Logging;

namespace mssql_mcp.Core.Logging;

/// <summary>
/// File sink for <see cref="MssqlMcpOptions.LogFile"/> per ADR-0011, with size-based
/// rotation per ADR-0030. Writes plain-text log lines (one per entry) to the configured
/// path. When the active file reaches <see cref="_maxBytes"/> bytes and
/// <see cref="_maxRolls"/> is positive, the file is closed and renamed through a
/// sequential chain (<c>&lt;path&gt;</c> → <c>&lt;path&gt;.1</c> → <c>&lt;path&gt;.2</c>
/// → …), with the oldest (<c>.{maxRolls}</c>) deleted first. <c>maxBytes=0</c> (or
/// <c>maxRolls=0</c>) disables rotation — the file grows unbounded, matching the
/// pre-ADR-0030 behavior.
///
/// Password obfuscation is applied here as a defense-in-depth measure, even though the
/// pipeline also installs <see cref="PasswordObfuscatingLoggerProvider"/>. This keeps the
/// file sink leak-proof regardless of which upstream provider routed the message.
/// </summary>
public sealed class FileLoggerProvider : ILoggerProvider
{
    private readonly string _path;
    private readonly long _maxBytes;
    private readonly int _maxRolls;
    private readonly Lock _gate = new();
    private StreamWriter _writer;
    private bool _disposed;

    /// <summary>
    /// Opens <paramref name="path"/> in append mode with UTF-8 encoding. The parent
    /// directory must exist; the file is created if missing.
    /// </summary>
    public FileLoggerProvider(string path)
        : this(path, maxBytes: 0, maxRolls: 0)
    {
    }

    /// <summary>
    /// Opens <paramref name="path"/> in append mode with UTF-8 encoding and configures
    /// size-based rotation per ADR-0030. Rotation triggers when the active file reaches
    /// <paramref name="maxBytes"/> bytes; <paramref name="maxRolls"/> archived files are
    /// retained (<c>.1</c>..<c>.{maxRolls}</c>). <c>maxBytes=0</c> or <c>maxRolls=0</c>
    /// disables rotation entirely.
    /// </summary>
    public FileLoggerProvider(string path, long maxBytes, int maxRolls)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (maxBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBytes), "Must be non-negative.");
        }
        if (maxRolls < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxRolls), "Must be non-negative.");
        }

        _path = path;
        _maxBytes = maxBytes;
        _maxRolls = maxRolls;
        _writer = CreateWriter(path);
    }

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName);

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _writer.Flush();
            _writer.Dispose();
        }
    }

    internal void Write(LogLevel logLevel, string categoryName, string message, Exception? exception)
    {
        string obfuscated = PasswordObfuscator.Obfuscate(message);
        var sb = new StringBuilder(64 + obfuscated.Length);
        sb.Append(DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture));
        sb.Append(" [").Append(logLevel).Append("] ");
        sb.Append(categoryName).Append(": ");
        sb.Append(obfuscated);
        if (exception is not null)
        {
            sb.Append(" | ").Append(PasswordObfuscator.Obfuscate(exception.ToString()));
        }
        sb.AppendLine();

        string line = sb.ToString();
        lock (_gate)
        {
            _writer.Write(line);
            _writer.Flush();
            if (_maxBytes > 0 && _maxRolls > 0)
            {
                long length = _writer.BaseStream.Length;
                if (length >= _maxBytes)
                {
                    Rotate();
                }
            }
        }
    }

    // Sequential rename: close the active writer, make <path>.1 free, rename <path> → <path>.1,
    // then open a writer at <path>. Runs under _gate — the caller already holds it.
    private void Rotate()
    {
        // Validate the whole chain before any rename/delete, including dangling archive
        // links. Checks are defense in depth, not atomic confinement against path races.
        ValidatePath(_path);
        for (int n = _maxRolls; n > 0; n--)
        {
            ValidatePath($"{_path}.{n}");
        }

        _writer.Flush();
        _writer.Dispose();

        try
        {
            ShiftArchives();
            File.Move(_path, $"{_path}.1", overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Another process can hold a log file open. Keep logging to the active file; the next
            // write tries the rotation again.
        }

        _writer = CreateWriter(_path);
    }

    // Shifts only up to the first free slot. A repeated rotation after a failed one then finds
    // the slot it already made free, and does not delete one more archive on every write.
    private void ShiftArchives()
    {
        int free = 1;
        while (free < _maxRolls && File.Exists($"{_path}.{free}"))
        {
            free++;
        }

        for (int n = free; n > 1; n--)
        {
            File.Move($"{_path}.{n - 1}", $"{_path}.{n}", overwrite: true);
        }
    }

    /// <summary>
    /// Defense-in-depth path validation (PB-2 hardening). Rejects paths containing
    /// <c>..</c> traversal segments and any symlink or reparse point in the file or
    /// parent path, including dangling links. Plain absolute and relative paths are
    /// permitted; no allowlist root is imposed.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// Thrown when <paramref name="path"/> contains <c>..</c> or a symlink/reparse point.
    /// </exception>
    private static void ValidatePath(string path)
    {
        // Reject traversal segments. Path.GetFullPath collapses them after the fact, so
        // we inspect the raw string — this catches both relative (../foo) and absolute
        // (/etc/../../foo) traversal shapes regardless of platform separator.
        if (path.Contains("..", StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "Log file path must not contain '..' traversal segments.",
                nameof(path));
        }

        // Link metadata must be inspected independently of File.Exists: a dangling link
        // is still an attacker-controlled path component.
        string resolved = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        for (string? component = resolved;
             component is not null;
             component = Path.GetDirectoryName(component))
        {
            FileSystemInfo entry = component == resolved
                ? new FileInfo(component)
                : new DirectoryInfo(component);
            bool isLink = entry.LinkTarget is not null;
            if (!isLink)
            {
                try
                {
                    isLink = (File.GetAttributes(component) & FileAttributes.ReparsePoint) != 0;
                }
                catch (FileNotFoundException)
                {
                    // A missing ordinary file is created by the writer.
                }
                catch (DirectoryNotFoundException)
                {
                    // Continue checking ancestors; opening a missing parent still fails.
                }
            }

            if (isLink)
            {
                throw new ArgumentException(
                    $"Log file path '{path}' contains a symlink or reparse point at '{component}'.",
                    nameof(path));
            }
        }
    }

    private static StreamWriter CreateWriter(string path)
    {
        ValidatePath(path);
        var stream = new FileStream(
            path,
            FileMode.Append,
            FileAccess.Write,
            FileShare.Read,
            bufferSize: 4096,
            useAsync: false);
        return new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
        {
            AutoFlush = true,
        };
    }

    private sealed class FileLogger(FileLoggerProvider owner, string categoryName) : ILogger
    {
        IDisposable ILogger.BeginScope<TState>(TState state) => NullScope.Instance;

        bool ILogger.IsEnabled(LogLevel logLevel) => true;

        void ILogger.Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            string message = formatter(state, exception);
            owner.Write(logLevel, categoryName, message, exception);
        }
    }

    private sealed class NullScope : IDisposable
    {
        /// <summary>Singleton instance — NullScope has no state to dispose.</summary>
        public static NullScope Instance { get; } = new();
        /// <summary>No-op — NullScope holds no resources.</summary>
        public void Dispose() { }
    }
}
