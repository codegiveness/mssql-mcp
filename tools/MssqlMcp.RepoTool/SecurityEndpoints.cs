using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MssqlMcp.RepoTool;

internal static partial class SecurityCommands
{
    internal const string EndpointAllowlistPath = ".github/endpoint-allowlist.txt";

    private static readonly TimeSpan EndpointTimeout = TimeSpan.FromSeconds(2);
    private static readonly RegexOptions EndpointOptions = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase;

    // Fragmented so the detector's own source never contains the names it searches for.
    private static readonly string[] ExfilHostNames = [
        "webhook" + ".site", "paste" + "bin.com", "ngro" + "k.io", "ngro" + "k-free.app", "ngro" + "k-free.dev",
        "discord" + ".com", "discordapp" + ".com", "transfer" + ".sh", "request" + "bin.com", "pipedream" + ".net",
        "interact" + ".sh", "oas" + "t.fun", "oas" + "t.live", "oas" + "t.pro", "oas" + "t.me",
        "oastif" + "y.com", "burpcollaborat" + "or.net", "canarytoken" + "s.com",
    ];
    private static readonly string[] ReservedHosts = ["example.com", "example.net", "example.org"];
    private static readonly string[] ShellNames = ["sh", "bash", "zsh", "dash", "ksh", "fish", "ash"];

    private static readonly Regex ExfilHost = new(
        @"(?<![A-Za-z0-9.-])(?:[A-Za-z0-9-]+\.)*(?:" + string.Join('|', ExfilHostNames.Select(Regex.Escape))
        + @")(?![A-Za-z0-9-])", EndpointOptions, EndpointTimeout);
    private static readonly Regex AllowlistEntry = new(@"\A[A-Za-z0-9][A-Za-z0-9.:-]*\z", EndpointOptions, EndpointTimeout);
    private static readonly Regex DottedAddress = new(@"\A\d{1,3}(?:\.\d{1,3}){3}\z", EndpointOptions, EndpointTimeout);
    private static readonly Regex UrlPattern = new(
        @"\b(?:https?|ftps?|wss?|sftp|ssh|git|tcp|udp)://(?:[^\s/@""'`<>)}\]]*@)?(\[[0-9A-Fa-f:.]+\]|[A-Za-z0-9.-]+)",
        EndpointOptions, EndpointTimeout);

    private static readonly string ShellAlternation = string.Join('|', ShellNames);
    private static readonly Regex DownloadPipe = new(
        @"\b(?:curl|wget)\b[^\n|]*\|\s*(?:sudo\s+)?(?:" + ShellAlternation + @")\b", EndpointOptions, EndpointTimeout);
    private static readonly Regex DownloadProcessSubstitution = new(
        @"\b(?:" + ShellAlternation + @")\s+<\(\s*(?:curl|wget)\b", EndpointOptions, EndpointTimeout);
    // The one-letter classes keep this pattern's own source line from matching the scan of this file.
    private static readonly Regex PowerShellDownloadPipe = new(
        @"\b(?:curl|wget|Invoke-WebRequest|Invoke-RestMethod|iwr|irm)\b[^\n]*\|\s*(?:[i]ex|Invoke-[E]xpression)\b",
        EndpointOptions, EndpointTimeout);
    private static readonly Regex ExecSink = new(
        @"\b(?:iex|Invoke-Expression|Invoke-Command|Start-Process|Assembly\.Load|Process\.Start|child_process|eval|exec|execFile|spawn)\b|\bFunction\s*\(",
        EndpointOptions, EndpointTimeout);
    private static readonly Regex WebDownload = new(
        @"\b(?:Invoke-WebRequest|Invoke-RestMethod|iwr|irm|DownloadString|DownloadFile|DownloadData|WebClient|Start-BitsTransfer)\b",
        EndpointOptions, EndpointTimeout);
    private static readonly Regex Base64Decode = new(
        @"\bFromBase64String\b|\batob\s*\(|\bBuffer\.from\s*\([^)]*base64|\bbase64\s+(?:-d|--decode|-D)\b|\bEncodedCommand\b",
        EndpointOptions, EndpointTimeout);
    private static readonly Regex Base64Pipeline = new(
        @"\bbase64\s+(?:-d|--decode|-D)\b[^\n]*\|\s*(?:sudo\s+)?(?:" + ShellAlternation + @")\b",
        EndpointOptions, EndpointTimeout);
    private static readonly Regex EncodedCommandArgument = new(
        @"(?:^|\s)[-/](?:e|enc|ec|EncodedCommand)\s+[A-Za-z0-9+/]{16,}={0,2}(?=$|[\s""'])",
        EndpointOptions, EndpointTimeout);
    private static readonly Regex LongBase64 = new(
        @"(?<![A-Za-z0-9+/=])[A-Za-z0-9+/]{200,}={0,2}(?![A-Za-z0-9+/=])", EndpointOptions, EndpointTimeout);

    private static readonly Regex IPv4 = new(@"\b(?:\d{1,3}\.){3}\d{1,3}\b", EndpointOptions, EndpointTimeout);
    private static readonly Regex IPv6 = new(
        @"(?<![A-Za-z0-9:.])(?:(?:[0-9A-Fa-f]{1,4}:){7}[0-9A-Fa-f]{1,4}|(?:[0-9A-Fa-f]{1,4}:){1,7}:|(?:[0-9A-Fa-f]{1,4}:){1,6}:[A-Za-z0-9A-Fa-f]{0,4}"
        + @"|(?:[0-9A-Fa-f]{1,4}:){1,5}(?::[0-9A-Fa-f]{1,4}){1,2}|(?:[0-9A-Fa-f]{1,4}:){1,4}(?::[0-9A-Fa-f]{1,4}){1,3}"
        + @"|(?:[0-9A-Fa-f]{1,4}:){1,3}(?::[0-9A-Fa-f]{1,4}){1,4}|(?:[0-9A-Fa-f]{1,4}:){1,2}(?::[0-9A-Fa-f]{1,4}){1,5}"
        + @"|[0-9A-Fa-f]{1,4}:(?::[0-9A-Fa-f]{1,4}){1,6}|:(?:(?::[0-9A-Fa-f]{1,4}){1,7}|:))(?![A-Za-z0-9:.])",
        EndpointOptions, EndpointTimeout);

    private static readonly Regex DockerFrom = new(
        @"^\s*FROM\s+(?:--\S+\s+)*([A-Za-z0-9][A-Za-z0-9._/-]*(?::[A-Za-z0-9._-]+)?(?:@sha256:[0-9a-f]+)?)",
        EndpointOptions, EndpointTimeout);
    private static readonly Regex WorkflowImage = new(
        @"^\s*(?:-\s+)?image:\s*[""']?([A-Za-z0-9][A-Za-z0-9._/-]*(?::[A-Za-z0-9._-]+)?(?:@sha256:[0-9a-f]+)?)",
        EndpointOptions, EndpointTimeout);
    private static readonly Regex DockerUri = new(
        @"docker://([A-Za-z0-9][A-Za-z0-9._/-]*(?::[A-Za-z0-9._-]+)?(?:@sha256:[0-9a-f]+)?)",
        EndpointOptions, EndpointTimeout);
    private static readonly Regex LockResolved = new(
        @"""resolved""\s*:\s*""([^""]+)""", EndpointOptions, EndpointTimeout);
    private static readonly Regex LockUrl = new(@"(?:https?|git\+https?)://[^\s""]+", EndpointOptions, EndpointTimeout);

    internal sealed record EndpointFinding(string Rule, string? File, int Line, string? Commit, string Indicator);

    private static HashSet<string> ReadEndpointAllowlist(string root)
    {
        var path = Path.Join(root, EndpointAllowlistPath);
        if (!File.Exists(path)) throw new SecurityPolicyException($"Missing reviewed allowlist: {EndpointAllowlistPath}");
        var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entries = File.ReadLines(path)
            .Select(raw => raw.Trim())
            .Select(line => line.IndexOf(" #", StringComparison.Ordinal) is var comment and >= 0 ? line[..comment].TrimEnd() : line)
            .Where(line => line.Length != 0 && !line.StartsWith('#'));
        foreach (var line in entries)
        {
            if (!AllowlistEntry.IsMatch(line)) throw new SecurityPolicyException($"Invalid allowlist entry: {line}");
            hosts.Add(line);
        }
        return hosts;
    }

    private static bool IsDependencyLock(string path)
    {
        var name = path[(path.LastIndexOf('/') + 1)..];
        return name == "package-lock.json"
            || (name.StartsWith("packages.", StringComparison.Ordinal) && name.EndsWith(".lock.json", StringComparison.Ordinal));
    }

    private static bool IsDockerfilePath(string path)
    {
        var name = path[(path.LastIndexOf('/') + 1)..];
        return name.StartsWith("Dockerfile", StringComparison.OrdinalIgnoreCase);
    }

    private static bool EndpointScope(string path)
    {
        if (path.StartsWith(".github/", StringComparison.Ordinal)) return true;
        var name = path[(path.LastIndexOf('/') + 1)..];
        if (IsDockerfilePath(path)) return true;
        if (name is "global.json" or "nuget.config") return true;
        if (path == ".config/dotnet-tools.json") return true;
        if (name == "package.json"
            && (path.StartsWith("npm/", StringComparison.Ordinal) || path.StartsWith(".config/", StringComparison.Ordinal))) return true;
        var extension = Path.GetExtension(name);
        if (extension is ".csproj" or ".props" or ".targets") return true;
        if (extension == ".cs"
            && (path.StartsWith("tools/", StringComparison.Ordinal) || path.StartsWith("src/", StringComparison.Ordinal))) return true;
        if (extension == ".js" && path.StartsWith("npm/", StringComparison.Ordinal)) return true;
        if (extension is ".sh" or ".bash" or ".ps1" or ".psm1" or ".cmd" or ".bat") return true;
        return IsDependencyLock(path);
    }

    internal static List<EndpointFinding> InspectLockLine(string path, int line, string text, string? commit = null)
    {
        var findings = new List<EndpointFinding>();
        var npm = path.EndsWith("package-lock.json", StringComparison.Ordinal);
        var matches = npm
            ? LockResolved.Matches(text).Cast<Match>().Select(match => match.Groups[1].Value)
            : LockUrl.Matches(text).Cast<Match>().Select(match => match.Value);
        foreach (var value in matches)
        {
            string indicator;
            if (Uri.TryCreate(value, UriKind.Absolute, out var uri))
            {
                var expected = npm ? "registry.npmjs.org" : "api.nuget.org";
                if (uri.Scheme == Uri.UriSchemeHttps && string.Equals(uri.Host, expected, StringComparison.OrdinalIgnoreCase)) continue;
                indicator = uri.Host.Length == 0 ? uri.Scheme : uri.Host;
            }
            // A value without a colon is a placeholder or a relative path, not a URL.
            else if (value.Contains(':', StringComparison.Ordinal))
            {
                // A fixed indicator: the URL can hold credentials and findings are printed.
                indicator = "unparseable-url";
            }
            else continue;
            if (!findings.Any(existing => existing.Indicator == indicator))
                findings.Add(new("lockfile-registry", path, line, commit, indicator));
        }
        return findings;
    }

    private static List<EndpointFinding> InspectEndpointLine(
        IReadOnlySet<string> allowlist, string path, int line, string text, bool includeAddresses, string? commit = null)
    {
        var findings = new List<EndpointFinding>();

        void Add(string rule, string indicator)
        {
            if (findings.Any(existing => existing.Rule == rule && existing.Indicator == indicator)) return;
            findings.Add(new(rule, path, line, commit, indicator));
        }

        foreach (Match match in ExfilHost.Matches(text))
            Add("exfil-host", match.Value.TrimEnd('.'));

        var unlistedHosts = UrlPattern.Matches(text)
            .Select(match => match.Groups[1].Value.Trim('[', ']').TrimEnd('.'))
            .Where(host => host.Contains('.', StringComparison.Ordinal) && !TryGetAddress(host, out _)
                && !IsExemptHost(host) && !ExfilHost.IsMatch(host) && !allowlist.Contains(host));
        foreach (var host in unlistedHosts)
            Add("unlisted-host", host);

        if (DownloadPipe.IsMatch(text)) Add("pipe-to-shell", "download|shell");
        if (DownloadProcessSubstitution.IsMatch(text)) Add("pipe-to-shell", "download<shell");
        if (PowerShellDownloadPipe.IsMatch(text)) Add("pipe-to-shell", "download|expression");
        if (ExecSink.IsMatch(text) && WebDownload.IsMatch(text)) Add("pipe-to-shell", "download-exec");

        if (Base64Pipeline.IsMatch(text)) Add("base64-exec", "base64|shell");
        if (Base64Decode.IsMatch(text) && ExecSink.IsMatch(text)) Add("base64-exec", "decode+exec");
        if (EncodedCommandArgument.IsMatch(text)) Add("base64-exec", "encoded-command");
        foreach (Match match in LongBase64.Matches(text))
            Add("base64-blob", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(match.Value)))[..16]);

        if (includeAddresses)
        {
            foreach (var address in IPv4.Matches(text).Select(match => match.Value).Where(address => !IsExemptAddress(address)))
                Add("ip-literal", address);
            var addressesV6 = IPv6.Matches(text)
                .Select(match => match.Value.Trim('[', ']'))
                .Where(address => IPAddress.TryParse(address, out var parsed)
                    && parsed.AddressFamily == AddressFamily.InterNetworkV6 && !IsExemptAddressV6(parsed));
            foreach (var address in addressesV6)
                Add("ip-literal", address);
        }

        if (IsDockerfilePath(path) || path.StartsWith(".github/workflows/", StringComparison.Ordinal))
        {
            var matches = IsDockerfilePath(path)
                ? DockerFrom.Matches(text).Cast<Match>()
                : WorkflowImage.Matches(text).Cast<Match>().Concat(DockerUri.Matches(text).Cast<Match>());
            var unlistedRegistries = matches
                .Select(match => ReferenceRegistry(match.Groups[1].Value))
                .OfType<string>()
                .Where(registry => !IsExemptHost(registry) && !allowlist.Contains(registry));
            foreach (var registry in unlistedRegistries)
                Add("unlisted-registry", registry);
        }

        return findings;
    }

    private static string? ReferenceRegistry(string reference)
    {
        if (reference.StartsWith('$')) return null;
        var slash = reference.IndexOf('/', StringComparison.Ordinal);
        if (slash < 0)
            return reference.Contains('.') || reference.Contains(':') ? reference : "docker.io";
        var first = reference[..slash];
        if (first.Contains('.') || first.Contains(':') || string.Equals(first, "localhost", StringComparison.OrdinalIgnoreCase))
            return first;
        return "docker.io";
    }

    private static bool TryGetAddress(string host, out IPAddress? address)
    {
        address = null;
        if (host.Contains(':', StringComparison.Ordinal)) return IPAddress.TryParse(host, out address);
        if (!DottedAddress.IsMatch(host)) return false;
        return IPAddress.TryParse(host, out address);
    }

    private static bool IsExemptHost(string host)
    {
        var lower = host.TrimEnd('.').ToLowerInvariant();
        if (lower is "localhost" || lower.EndsWith(".localhost", StringComparison.Ordinal)
            || lower.EndsWith(".example", StringComparison.Ordinal) || lower.EndsWith(".invalid", StringComparison.Ordinal)
            || lower.EndsWith(".test", StringComparison.Ordinal)) return true;
        return ReservedHosts.Any(reserved =>
            lower == reserved || lower.EndsWith("." + reserved, StringComparison.Ordinal));
    }

    private static bool IsExemptAddress(string address)
    {
        if (!DottedAddress.IsMatch(address) || !IPAddress.TryParse(address, out var parsed)) return false;
        var bytes = parsed.GetAddressBytes();
        return bytes[0] is 0 or 127 || DocumentationPrefixes.Any(prefix => bytes.AsSpan(0, 3).SequenceEqual(prefix));
    }

    // RFC 5737 documentation ranges: 192.0.2.0/24, 198.51.100.0/24, 203.0.113.0/24.
    private static readonly byte[][] DocumentationPrefixes = [[192, 0, 2], [198, 51, 100], [203, 0, 113]];

    private static bool IsExemptAddressV6(IPAddress parsed)
    {
        if (IPAddress.IsLoopback(parsed) || parsed.Equals(IPAddress.IPv6Any)) return true;
        var bytes = parsed.GetAddressBytes();
        return bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x0d && bytes[3] == 0xb8;
    }

    private static async Task<List<EndpointFinding>> ScanEndpointTreeAsync(string allowlistRoot, string repository)
    {
        var allowlist = ReadEndpointAllowlist(allowlistRoot);
        var listed = await ScanProcessAsync("git", ["ls-files", "-z"], repository);
        if (listed.ExitCode != 0) throw new SecurityPolicyException("Unable to list tracked files for endpoint scanning");
        var findings = new List<EndpointFinding>();
        foreach (var path in listed.StandardOutput.Split('\0', StringSplitOptions.RemoveEmptyEntries)
                     .Where(EndpointScope).Order(StringComparer.Ordinal))
        {
            var file = Path.Join(repository, path);
            if (!File.Exists(file)) continue;
            var line = 0;
            foreach (var text in File.ReadLines(file))
            {
                line++;
                if (IsDependencyLock(path))
                    findings.AddRange(InspectLockLine(path, line, text));
                else
                    findings.AddRange(InspectEndpointLine(allowlist, path, line, text, includeAddresses: true));
            }
        }
        return findings;
    }

    private static async Task<List<EndpointFinding>> ScanEndpointHistoryAsync(string allowlistRoot, string repository)
    {
        var allowlist = ReadEndpointAllowlist(allowlistRoot);
        var log = await ScanProcessAsync("git", [
            "log", "--all", "-p", "--no-color", "--unified=0", "--no-ext-diff", "--no-renames",
            "--diff-merges=first-parent", "--format=%x00%H %ct"], repository);
        if (log.ExitCode != 0) throw new SecurityPolicyException("Unable to read Git history for endpoint scanning");
        var occurrences = new Dictionary<string, (long Timestamp, EndpointFinding Finding)>(StringComparer.Ordinal);
        string? commit = null;
        long timestamp = 0;
        string? path = null;
        var lineNumber = 0;
        var inHunk = false;
        foreach (var text in log.StandardOutput.Split('\n').Select(raw => raw.TrimEnd('\r')))
        {
            if (text.StartsWith('\0'))
            {
                var parts = text[1..].Split(' ', 2);
                commit = parts[0];
                timestamp = parts.Length > 1 && long.TryParse(parts[1], out var value) ? value : 0;
                path = null;
                inHunk = false;
                lineNumber = 0;
                continue;
            }
            if (text.StartsWith("diff --git ", StringComparison.Ordinal))
            {
                path = null;
                inHunk = false;
                lineNumber = 0;
                continue;
            }
            if (!inHunk && text.StartsWith("+++ ", StringComparison.Ordinal))
            {
                var target = text[4..];
                path = target == "/dev/null" ? null : target.StartsWith("b/", StringComparison.Ordinal) ? target[2..] : target;
                continue;
            }
            if (!inHunk && text.StartsWith("@@ ", StringComparison.Ordinal))
            {
                inHunk = true;
                var plus = text.IndexOf(" +", StringComparison.Ordinal);
                if (plus >= 0)
                {
                    var start = plus + 2;
                    var end = start;
                    while (end < text.Length && char.IsDigit(text[end])) end++;
                    lineNumber = int.TryParse(text[start..end], out var number) ? number : 0;
                }
                continue;
            }
            if (!inHunk || path is null || commit is null || !text.StartsWith('+')) continue;
            var content = text[1..];
            if (content.Length > 0 && EndpointScope(path))
            {
                IEnumerable<EndpointFinding> found = IsDependencyLock(path)
                    ? InspectLockLine(path, lineNumber, content, commit)
                    : InspectEndpointLine(allowlist, path, lineNumber, content, includeAddresses: true, commit);
                foreach (var finding in found)
                {
                    var key = finding.Rule + "\0" + finding.File + "\0" + finding.Indicator;
                    if (!occurrences.TryGetValue(key, out var existing) || timestamp < existing.Timestamp)
                        occurrences[key] = (timestamp, finding);
                }
            }
            lineNumber++;
        }

        return [.. occurrences.Values.Select(entry => entry.Finding)];
    }

    private static async Task<bool> EndpointAuditAsync(string root, string reports, bool history)
    {
        var findings = history
            ? await ScanEndpointHistoryAsync(root, root)
            : await ScanEndpointTreeAsync(root, root);
        var ordered = findings
            .OrderBy(item => item.File, StringComparer.Ordinal)
            .ThenBy(item => item.Line)
            .ThenBy(item => item.Rule, StringComparer.Ordinal)
            .ThenBy(item => item.Indicator, StringComparer.Ordinal)
            .ToList();
        var array = new JsonArray();
        foreach (var finding in ordered)
        {
            array.Add(new JsonObject
            {
                ["Rule"] = finding.Rule,
                ["File"] = finding.File,
                ["Line"] = finding.Line,
                ["Commit"] = finding.Commit,
                ["Indicator"] = finding.Indicator,
            });
        }
        var report = Path.Join(reports, history ? "endpoints-history.json" : "endpoints.json");
        WriteJson(report, array);
        Console.WriteLine(history
            ? $"Endpoint history (report-only): {array.Count} finding(s); report: {report}"
            : $"Endpoints: {array.Count} finding(s); report: {report}");
        foreach (var finding in ordered)
        {
            var origin = finding.Commit is null ? string.Empty : $" commit {finding.Commit}";
            Console.WriteLine($"  {finding.Rule}: {finding.File}:{finding.Line}{origin} {finding.Indicator}");
        }
        return !history && ordered.Count > 0;
    }
}
