using System.IO.Pipelines;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using mssql_mcp.Core;
using mssql_mcp.Core.Configuration;
using NSubstitute;

namespace mssql_mcp.Tools.Tests;

/// <summary>
/// Speaks MCP to the real server definition over an in-memory transport and compares what a client
/// sees with the files in Contract/. Existing clients depend on these names, parameters and hints.
/// After an intended change, copy the reported .actual.json over the file and review the diff.
/// </summary>
public class McpContractTests
{
    private static readonly JsonSerializerOptions Indented = new()
    {
        WriteIndented = true,
        NewLine = "\n",
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    [Theory]
    [InlineData(AccessMode.Restricted, "restricted.json")]
    [InlineData(AccessMode.Unrestricted, "unrestricted.json")]
    public async Task ServerDefinition_MatchesTheRecordedContract(AccessMode mode, string file)
    {
        await using Session session = await Session.StartAsync(mode, Substitute.For<ISqlExecutor>());

        IList<McpClientTool> tools = await session.Client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);
        var contract = new JsonObject
        {
            ["instructions"] = session.Client.ServerInstructions,
            ["tools"] = new JsonArray([.. tools
                .OrderBy(tool => tool.Name, StringComparer.Ordinal)
                .Select(tool => JsonSerializer.SerializeToNode(tool.ProtocolTool, McpJsonUtilities.DefaultOptions))]),
        };
        string actual = contract.ToJsonString(Indented) + "\n";

        string path = Path.Join(AppContext.BaseDirectory, "Contract", file);
        string actualPath = Path.ChangeExtension(path, ".actual.json");
        await File.WriteAllTextAsync(actualPath, actual, TestContext.Current.CancellationToken);
        string expected = await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);
        Assert.True(expected == actual, $"The MCP contract changed. Compare Contract/{file} with {actualPath}");
    }

    [Fact]
    public async Task RestrictedServer_RejectsWriteWithoutReachingTheDatabase()
    {
        ISqlExecutor executor = Substitute.For<ISqlExecutor>();
        await using Session session = await Session.StartAsync(AccessMode.Restricted, executor);

        CallToolResult result = await session.Client.CallToolAsync("execute_sql",
            new Dictionary<string, object?> { ["sql"] = "DROP TABLE dbo.Orders" },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Contains("GUARD", Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text, StringComparison.Ordinal);
        Assert.Empty(executor.ReceivedCalls());
    }

    private sealed class Session : IAsyncDisposable
    {
        private readonly ServiceProvider _services;
        private readonly CancellationTokenSource _stop;
        private readonly Task _run;

        private Session(ServiceProvider services, McpClient client, Task run, CancellationTokenSource stop)
        {
            _services = services;
            Client = client;
            _run = run;
            _stop = stop;
        }

        internal McpClient Client { get; }

        internal static async Task<Session> StartAsync(AccessMode mode, ISqlExecutor executor)
        {
            Pipe toServer = new();
            Pipe toClient = new();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddMssqlMcpServer(new MssqlMcpOptions { ConnectionString = "Server=unused", AccessMode = mode })
                .WithStreamServerTransport(toServer.Reader.AsStream(), toClient.Writer.AsStream());
            services.AddSingleton(executor);

            ServiceProvider provider = services.BuildServiceProvider();
            var stop = new CancellationTokenSource();
            Task run = provider.GetRequiredService<McpServer>().RunAsync(stop.Token);
            McpClient client = await McpClient.CreateAsync(
                new StreamClientTransport(toServer.Writer.AsStream(), toClient.Reader.AsStream()),
                cancellationToken: TestContext.Current.CancellationToken);
            return new Session(provider, client, run, stop);
        }

        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync();
            await _stop.CancelAsync();
            try
            {
                await _run;
            }
            catch (OperationCanceledException)
            {
                // Expected when the server stops through the token.
            }
            await _services.DisposeAsync();
            _stop.Dispose();
        }
    }
}
