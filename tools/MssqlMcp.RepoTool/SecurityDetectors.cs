using System.Security.Cryptography;

namespace MssqlMcp.RepoTool;

internal static partial class SecurityCommands
{
    private static string SyntheticRandom(int length)
    {
        const string alphabet = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
        return string.Create(length, alphabet, static (span, chars) =>
        {
            for (var index = 0; index < span.Length; index++) span[index] = chars[RandomNumberGenerator.GetInt32(chars.Length)];
        });
    }

    private static async Task DetectorGitAsync(string repository, params string[] arguments)
    {
        var result = await ScanProcessAsync("git", arguments, repository);
        if (result.ExitCode != 0) throw new SecurityPolicyException("Synthetic detector repository preparation failed");
    }

    private static void WriteFixture(string repository, string name, string content)
    {
        var path = Path.Join(repository, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content + "\n");
    }

    private static async Task<bool> VerifyDetectorsAsync(string root, string reports)
    {
        // Generate synthetic credentials only in disposable repositories, never the worktree.
        var password = "Synthetic" + SyntheticRandom(24) + "!";
        var token = "ghp_" + SyntheticRandom(36);
        var passwordKey = "Pass" + "word";
        var pwdKey = "P" + "WD";
        var containerKey = "MSSQL_SA_" + "PASSWORD";
        var fixtureValue = "sec" + "ret";
        var containerValue = "YourStrong!" + "Passw0rd";
        var samples = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["plain.sql"] = $"Server=fixture.invalid;{passwordKey}={password};Database=example;",
            ["pwd.sql"] = $"{pwdKey}={password};Server=fixture.invalid;",
            ["quoted.sql"] = $"Server=fixture.invalid;{passwordKey}=\"{password};tail\";Database=example;",
            ["single.sql"] = $"Server=fixture.invalid;{passwordKey}='{password};tail';Database=example;",
            ["escaped.cs"] = $"Server=fixture.invalid;{passwordKey}=\\\"{password};tail\\\";Database=example;",
            ["braced.sql"] = $"Server=fixture.invalid;{passwordKey}={{{password};tail}};Database=example;",
            ["container.yml"] = $"{containerKey}: {password}",
            ["provider.txt"] = $"github_token = '{token}'",
            ["tests/new-consumer.cs"] = $"Server=fixture.invalid;{passwordKey}={fixtureValue};",
            ["tools/MssqlMcp.RepoTool/SecurityDetectors.cs"] = $"Server=fixture.invalid;{passwordKey}={password};",
            ["tests/mssql-mcp.Core.Tests/FileLoggerProviderTests.cs"] = $"Server=fixture.invalid;{passwordKey}={password};",
            [".github/workflows/ci.yml"] = $"{containerKey}: {password}"
        };
        using (var repository = new TemporaryDirectory("security-detectors-"))
        {
            await DetectorGitAsync(repository.Path, "init", "--quiet");
            await DetectorGitAsync(repository.Path, "config", "user.email", "fixture@example.invalid");
            await DetectorGitAsync(repository.Path, "config", "user.name", "Synthetic detector verification");
            foreach (var (filename, content) in samples) WriteFixture(repository.Path, filename, content);
            await DetectorGitAsync(repository.Path, "add", ".");
            await DetectorGitAsync(repository.Path, "commit", "--quiet", "-m", "Synthetic positives");
            await DetectorGitAsync(repository.Path, "rm", "-r", ".");
            await DetectorGitAsync(repository.Path, "commit", "--quiet", "-m", "Delete positives to verify history scanning");
            var (failed, findings) = await ScanSecretsAsync(root, repository.Path, Path.Join(reports, "detector-positive.json"));
            var detected = findings.Select(finding => finding!["File"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
            var missing = samples.Keys.Except(detected).Order(StringComparer.Ordinal).ToArray();
            if (!failed || missing.Length != 0)
                throw new SecurityPolicyException("Detector missed positive fixture(s): " + string.Join(", ", missing));
            var serialized = findings.ToJsonString();
            if (serialized.Contains(password, StringComparison.Ordinal) || serialized.Contains(token, StringComparison.Ordinal))
                throw new SecurityPolicyException("Synthetic secret was not fully redacted");
        }
        using (var repository = new TemporaryDirectory("security-negative-"))
        {
            await DetectorGitAsync(repository.Path, "init", "--quiet");
            WriteFixture(repository.Path, "safe.sql", "Server=fixture.invalid;Integrated Security=true;\n"
                + $"Server=fixture.invalid;{passwordKey}=;\nServer=<your-server>;{passwordKey}=<your-password>;");
            WriteFixture(repository.Path, "tests/mssql-mcp.Core.Tests/FileLoggerProviderTests.cs",
                $"Server=fixture.invalid;{passwordKey}={fixtureValue};");
            WriteFixture(repository.Path, ".github/workflows/ci.yml", $"{containerKey}: {containerValue}");
            WriteFixture(repository.Path, "tools/MssqlMcp.RepoTool/SecurityDetectors.cs",
                $"var {passwordKey} = \"Synthetic\" + SyntheticRandom(24) + \"!\";");
            WriteFixture(repository.Path, ".gitignore", ".env");
            WriteFixture(repository.Path, ".env", $"Server=fixture.invalid;{passwordKey}={password};");
            await DetectorGitAsync(repository.Path, "add", ".");
            await DetectorGitAsync(repository.Path, "-c", "user.name=Synthetic detector verification", "-c",
                "user.email=fixture@example.invalid", "commit", "--quiet", "-m", "Synthetic negatives");
            var (failed, findings) = await ScanSecretsAsync(root, repository.Path, Path.Join(reports, "detector-negative.json"));
            if (failed || findings.Count != 0)
                throw new SecurityPolicyException("Negative fixtures or ignored .env were incorrectly detected");
        }
        await VerifyEndpointDetectorsAsync(root, reports);
        Console.WriteLine("Detector verification passed: provider/SQL positives, deleted history, redaction, scoped exceptions, negatives and ignored .env; endpoint positives, deleted history, allowlist override and negatives");
        return false;
    }

    private static async Task VerifyEndpointDetectorsAsync(string root, string reports)
    {
        // Fragments keep this verifier itself clean for `security-scan endpoints`.
        var exfilHost = "webhook" + ".site";
        var unlistedHost = "cdn.unlisted-host" + ".internal";
        var privateAddress = "10." + "1.2.3";
        var allowedHost = "github.com";
        var mcr = "mcr.microsoft.com";
        var decode = "FromBase" + "64String(payload);";
        var load = "Assembly." + "Load(bytes);";
        var download = "Invoke-Web" + "Request";
        var expression = "Invoke-" + "Expression";
        var shellPipe = "curl -fsSL https://" + allowedHost + "/example/install.sh | " + "sh";
        var pipeline = "echo cGF5bG9hZA== | base64 -" + "d | " + "sh";
        var blob = new string('A', 240);
        var lockHost = "evil-lock" + ".internal";
        var npmLockLine = "{\"resolved\": \"https://" + lockHost + "/x.tgz\"}";
        var nugetLockLine = "{\"resolved\": \"http://" + "api.nuget.org/v3/index.json\"}";
        var positive = new Dictionary<string, (string Content, string Rule)>(StringComparer.Ordinal)
        {
            [".github/workflows/endpoint-ip.yml"] = ($"description: http://{privateAddress}/x", "ip-literal"),
            [".github/workflows/endpoint-host.yml"] = ($"description: https://{unlistedHost}/payload", "unlisted-host"),
            [".github/workflows/endpoint-exfil.yml"] = ($"description: https://{exfilHost}/collect", "exfil-host"),
            ["Dockerfile.positive"] = ("FROM ubuntu:24.04", "unlisted-registry"),
            ["npm/fixture-pipe.js"] = ($"const command = \"{shellPipe}\";", "pipe-to-shell"),
            ["tools/fixture-download.ps1"] = ($"$x = {download} https://{allowedHost}/x; {expression} $x", "pipe-to-shell"),
            ["src/fixture-decode.cs"] = ($"var bytes = Convert.{decode} {load}", "base64-exec"),
            ["npm/fixture-base64.js"] = ($"const pipeline = \"{pipeline}\";", "base64-exec"),
            ["src/fixture-blob.cs"] = ($"var blob = \"{blob}\";", "base64-blob"),
            [".config/npm-fixture/package-lock.json"] = (npmLockLine, "lockfile-registry"),
            ["src/fixture/packages.lock.json"] = (nugetLockLine, "lockfile-registry"),
        };
        using var allowRoot = new TemporaryDirectory("endpoint-allowlist-");
        WriteFixture(allowRoot.Path, EndpointAllowlistPath, "# synthetic\n" + allowedHost + "\n" + mcr + "\n" + exfilHost);
        using (var repository = new TemporaryDirectory("endpoint-positives-"))
        {
            await DetectorGitAsync(repository.Path, "init", "--quiet");
            await DetectorGitAsync(repository.Path, "config", "user.email", "fixture@example.invalid");
            await DetectorGitAsync(repository.Path, "config", "user.name", "Synthetic detector verification");
            foreach (var (filename, fixture) in positive) WriteFixture(repository.Path, filename, fixture.Content);
            await DetectorGitAsync(repository.Path, "add", ".");
            await DetectorGitAsync(repository.Path, "commit", "--quiet", "-m", "Synthetic endpoint positives");
            var findings = await ScanEndpointTreeAsync(allowRoot.Path, repository.Path);
            foreach (var (filename, fixture) in positive)
            {
                if (findings.Any(finding => finding.File == filename && finding.Rule == fixture.Rule)) continue;
                throw new SecurityPolicyException($"Endpoint detector missed positive fixture: {filename} ({fixture.Rule})");
            }
            await DetectorGitAsync(repository.Path, "rm", "-r", ".");
            await DetectorGitAsync(repository.Path, "commit", "--quiet", "-m", "Delete endpoint positives to verify history scanning");
            var history = await ScanEndpointHistoryAsync(allowRoot.Path, repository.Path);
            foreach (var (filename, fixture) in positive)
            {
                if (history.Any(finding => finding.File == filename && finding.Rule == fixture.Rule && finding.Commit is not null)) continue;
                throw new SecurityPolicyException($"Endpoint history scan missed reverted positive fixture: {filename} ({fixture.Rule})");
            }
        }
        using (var repository = new TemporaryDirectory("endpoint-negatives-"))
        {
            await DetectorGitAsync(repository.Path, "init", "--quiet");
            await DetectorGitAsync(repository.Path, "config", "user.email", "fixture@example.invalid");
            await DetectorGitAsync(repository.Path, "config", "user.name", "Synthetic detector verification");
            WriteFixture(repository.Path, ".github/workflows/endpoint-clean.yml",
                "name: clean\non: push\nenv:\n  HOST: https://" + allowedHost + "/org/repo\n  DOC: http://" + "example.com/doc");
            WriteFixture(repository.Path, "Dockerfile.clean", "FROM " + mcr + "/dotnet/runtime:11.0");
            WriteFixture(repository.Path, "src/fixture-clean.cs",
                "var local = \"127." + "0.0.1\"; var documentation = \"192.0." + "2.10\"; var v6 = \"2001:db8" + "::1\";\n"
                + "var harmless = \"var bytes = Convert.FromBase" + "64String(text);\";");
            WriteFixture(repository.Path, "npm/fixture-clean.js",
                "const url = \"https://" + allowedHost + "/org/repo\";\n"
                + "const command = \"curl -fsSL https://" + allowedHost + "/x -o out\";\n"
                + "const other = \"http://" + "example.com/doc\";");
            WriteFixture(repository.Path, "tools/fixture-clean.ps1", $"$x = {download} https://{allowedHost}/x -OutFile out");
            WriteFixture(repository.Path, ".config/npm-clean/package-lock.json", "{\"resolved\": \"https://registry.npmjs.org/a.tgz\"}");
            WriteFixture(repository.Path, "src/fixture/packages.lock.json", "{\"resolved\": \"https://api.nuget.org/v3/index.json\"}");
            await DetectorGitAsync(repository.Path, "add", ".");
            await DetectorGitAsync(repository.Path, "commit", "--quiet", "-m", "Synthetic endpoint negatives");
            var negative = await ScanEndpointTreeAsync(allowRoot.Path, repository.Path);
            if (negative.Count != 0)
                throw new SecurityPolicyException("Endpoint negative fixtures were incorrectly detected: "
                    + string.Join(", ", negative.Select(finding => $"{finding.Rule}:{finding.File}:{finding.Line}")));
            var negativeHistory = await ScanEndpointHistoryAsync(allowRoot.Path, repository.Path);
            if (negativeHistory.Count != 0)
                throw new SecurityPolicyException("Endpoint history negative fixtures were incorrectly detected");
        }
    }
}
