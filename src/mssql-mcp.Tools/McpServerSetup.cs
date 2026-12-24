using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;
using mssql_mcp.Core;
using mssql_mcp.Core.Configuration;
using mssql_mcp.Core.Guard;

namespace mssql_mcp.Tools;

/// <summary>
/// The one definition of the MCP server: services, tools, annotations and instructions.
/// The app adds the stdio transport; the contract tests add an in-memory one.
/// </summary>
public static class McpServerSetup
{
    /// <summary>
    /// Registers the server for the resolved options. The caller adds logging and a transport.
    /// </summary>
    public static IMcpServerBuilder AddMssqlMcpServer(this IServiceCollection services, MssqlMcpOptions options)
    {
        // Both injection shapes share the already-resolved CLI/environment configuration.
        services.AddSingleton(options);
        services.AddSingleton(Options.Create(options));

        services.AddSingleton<ISqlExecutor>(sp =>
            new SqlExecutor(options.ConnectionString, options.QueryTimeout,
                options.RetryCount, options.RetryIntervalMin, options.RetryIntervalMax,
                sp.GetRequiredService<ILogger<SqlExecutor>>(), options.RetryWrites));

        services.AddSingleton<IGuard>(sp =>
            new SqlGuard(options, sp.GetRequiredService<ILogger<SqlGuard>>()));

        // Programmatic tool registration (ADR-0017). Replaces WithToolsFromAssembly so the
        // execute_sql annotations can vary by AccessMode at runtime: ReadOnly=false/Destructive=true
        // in Unrestricted mode, ReadOnly=true/Destructive=false in Restricted mode. The [McpServerTool]
        // attributes on the tool classes stay as documentation of intent but are overridden here by
        // McpServerToolCreateOptions (DeriveOptions uses ??=, so passed-in options win over attributes).
        bool unrestricted = options.AccessMode == AccessMode.Unrestricted;

        // Discovery (4) — read-only in both modes.
        AddTool<DatabaseTools>(services, nameof(DatabaseTools.ListDatabases), readOnly: true, destructive: false);
        AddTool<DatabaseTools>(services, nameof(DatabaseTools.ListSchemas), readOnly: true, destructive: false);
        AddTool<DatabaseTools>(services, nameof(DatabaseTools.ListObjects), readOnly: true, destructive: false);
        AddTool<DatabaseTools>(services, nameof(DatabaseTools.GetObjectDetails), readOnly: true, destructive: false);
        // SQL (2) — execute_sql varies by mode; explain_query is always read-only.
        AddTool<SqlTools>(services, nameof(SqlTools.ExecuteSql),
            readOnly: !unrestricted,
            destructive: unrestricted,
            idempotent: false);
        AddTool<PlanTools>(services, nameof(PlanTools.ExplainQuery), readOnly: true, destructive: false);
        // Ops (3) — read-only in both modes.
        AddTool<OpsTools>(services, nameof(OpsTools.AnalyzeIndexes), readOnly: true, destructive: false);
        AddTool<OpsTools>(services, nameof(OpsTools.GetTopQueries), readOnly: true, destructive: false);
        AddTool<OpsTools>(services, nameof(OpsTools.AnalyzeDbHealth), readOnly: true, destructive: false);

        return services.AddMcpServer(server => server.ServerInstructions =
            "Microsoft SQL Server tools. Before writing SQL, find tables with list_objects (search matches part of a name) and read "
            + "columns with get_object_details; its foreign_keys section shows how tables join. Omit database to use the current database; "
            + "list_databases shows the others. "
            + (unrestricted
                ? "Access mode: unrestricted. execute_sql commits INSERT, UPDATE, DELETE and DDL immediately. "
                : "Access mode: restricted. execute_sql accepts only SELECT and WITH statements. ")
            + "When a column or table name is wrong, the error lists the real names: correct the query from it.");
    }

    // Each tool is registered as a factory (Func<IServiceProvider, McpServerTool>) so the runtime
    // app provider is passed to McpServerToolCreateOptions.Services, matching the SDK's internal
    // WithToolsFromAssembly behavior. The createTargetFunc resolves the tool class from that same
    // provider per invocation via ActivatorUtilities.CreateInstance.
    private static void AddTool<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicMethods | DynamicallyAccessedMemberTypes.PublicConstructors)] TTool>(
        IServiceCollection services, string methodName, bool readOnly, bool destructive, bool idempotent = true)
        where TTool : class
    {
        MethodInfo method = typeof(TTool).GetMethod(methodName, BindingFlags.Public | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"Tool method '{methodName}' not found on {typeof(TTool).Name}.");
        services.AddSingleton(sp => McpServerTool.Create(
            method,
            static r => ActivatorUtilities.CreateInstance(r.Services!, typeof(TTool)),
            new McpServerToolCreateOptions
            {
                Services = sp,
                ReadOnly = readOnly,
                Destructive = destructive,
                Idempotent = idempotent,
                OpenWorld = false,
            }));
    }
}
