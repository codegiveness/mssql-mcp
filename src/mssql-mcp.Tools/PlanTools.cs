using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using mssql_mcp.Core;
using mssql_mcp.Core.Configuration;
using mssql_mcp.Core.Guard;
using mssql_mcp.Tools.Json;

namespace mssql_mcp.Tools;

/// <summary>
/// Execution-plan tools (the <c>explain_query</c> surface). Uses <c>SET SHOWPLAN_XML ON</c>
/// to obtain the estimated plan without executing the query. The Guard validates the SQL
/// in BOTH Restricted and Unrestricted modes per ADR-0016 — there is no legitimate reason
/// to bypass plan analysis even in Unrestricted mode.
/// </summary>
[McpServerToolType]
public sealed class PlanTools
{
    private const string ShowPlanNamespace = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
    private const int TopOperationsLimit = 5;

    private static readonly XNamespace Ns = ShowPlanNamespace;

    private readonly ISqlExecutor _executor;
    private readonly IGuard _guard;
    private readonly MssqlMcpOptions _options;
    private readonly ILogger<PlanTools> _logger;

    public PlanTools(ISqlExecutor executor, IGuard guard, IOptions<MssqlMcpOptions> options, ILogger<PlanTools> logger)
    {
        ArgumentNullException.ThrowIfNull(executor);
        ArgumentNullException.ThrowIfNull(guard);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);
        _executor = executor;
        _guard = guard;
        _options = options.Value;
        _logger = logger;
    }

    /// <summary>
    /// Returns the execution plan for a T-SQL query without executing it. Summary format
    /// extracts estimated cost, missing indexes, warnings, and top 5 operations. XML format
    /// returns the raw SHOWPLAN_XML. Guard validation runs in BOTH modes (no bypass).
    /// </summary>
    [McpServerTool(Name = "explain_query", Title = "Explain query", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("Returns the execution plan for a T-SQL query without executing it. Summary format extracts estimated cost, missing indexes, warnings, and top 5 operations. XML format returns raw SHOWPLAN_XML. Guard validates in both Restricted and Unrestricted modes.")]
    public async Task<CallToolResult> ExplainQuery(
        [Description("The T-SQL query to get an execution plan for.")] string sql,
        [Description("Output format: 'summary' (default) or 'xml'."), Optional, DefaultParameterValue(null)] string? format,
        CancellationToken ct)
    {
        _logger.LogInformation("[tool] explain_query invoked (format={Format})", format ?? "<summary>");

        // ValidateStrict always runs the AST allowlist (ADR-0006) regardless of AccessMode —
        // explain_query does not bypass even in Unrestricted mode.
        GuardResult guardResult = _guard.ValidateStrict(sql);
        if (!guardResult.Accepted)
        {
            GuardRejection rejection = guardResult.Rejection
                ?? new GuardRejection("non_select_statement", "[guard] Rejected with no reason.");
            return ToolErrors.GuardRejection(rejection);
        }
        if (guardResult.WrappedSql is null)
        {
            return ToolErrors.Internal(new InvalidOperationException("Guard accepted but WrappedSql was null."));
        }

        string planXml;
        bool rawXml = string.Equals(format, "xml", StringComparison.OrdinalIgnoreCase);
        try
        {
            planXml = await _executor.ExecuteShowPlanXmlAsync(guardResult.WrappedSql, rawXml ? _options.MaxResultBytes : 0, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            _logger.LogError("[timeout] explain_query exceeded {Timeout}s command timeout", _options.QueryTimeout);
            return ToolErrors.Timeout(_options.QueryTimeout);
        }
        catch (SqlException ex)
        {
            _logger.LogError("[sql] explain_query failed: {Message} (code {Number}, severity {Severity})", ex.Message, ex.Number, ex.Class);
            return ToolErrors.SqlErrorOrConnection(ex, await _executor.FindNameSuggestionsAsync(ex, sql, ct).ConfigureAwait(false));
        }
        catch (PlanTooLargeException ex)
        {
            return ToolErrors.PlanTooLarge(ex.MaxBytes);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[internal] explain_query unhandled exception: {Type}: {Message}", ex.GetType().Name, ex.Message);
            return ToolErrors.Internal(ex);
        }

        // format: "xml" returns raw SHOWPLAN_XML; anything else (null, "summary", unknown) → summary.
        if (rawXml)
        {
            _logger.LogInformation("[tool] explain_query returned xml plan ({Bytes} bytes)", Encoding.UTF8.GetByteCount(planXml));
            return _options.MaxResultBytes > 0 && Encoding.UTF8.GetByteCount(planXml) > _options.MaxResultBytes
                ? ToolErrors.PlanTooLarge(_options.MaxResultBytes)
                : ToolErrors.Success(planXml);
        }

        QueryPlanSummary summary = BuildSummary(planXml);
        string json = JsonSerializer.Serialize(summary, McpJsonContext.Default.QueryPlanSummary);
        _logger.LogInformation("[tool] explain_query returned summary");
        return ToolErrors.Success(json);
    }

    /// <summary>
    /// Parses SHOWPLAN_XML and extracts: estimated total cost, missing indexes, warnings,
    /// and top 5 RelOp nodes sorted by estimated cost (CPU + IO) descending. Per ADR-0016.
    /// </summary>
    private static QueryPlanSummary BuildSummary(string planXml)
    {
        XDocument doc = XDocument.Parse(planXml);

        // StmtSimple carries StatementSubTreeCost — use it as the canonical total cost.
        double totalCost = doc.Descendants(Ns + "StmtSimple")
            .Select(s => TryParseDouble(s.Attribute("StatementSubTreeCost")?.Value))
            .Where(v => v.HasValue)
            .Sum(v => v.GetValueOrDefault());

        List<MissingIndexPayload> missingIndexes =
        [
            .. doc.Descendants(Ns + "MissingIndex")
                .Select(BuildMissingIndex),
        ];

        List<string> warnings =
        [
            .. doc.Descendants(Ns + "Warnings")
                .SelectMany(w =>
                {
                    var attrNames = w.Attributes()
                        .Where(a => string.Equals(a.Value, "true", StringComparison.OrdinalIgnoreCase))
                        .Select(a => a.Name.LocalName);
                    var elementNames = w.Elements()
                        .Select(e => e.Name.LocalName);
                    return attrNames.Concat(elementNames);
                })
                .Select(ToWarningName),
        ];

        // Each RelOp carries EstimateCPU + EstimateIO. Cost = CPU + IO. Descending, take top 5.
        List<RelOpSummary> topOps =
        [
            .. doc.Descendants(Ns + "RelOp")
                .Select(BuildRelOpSummary)
                .OrderByDescending(r => r.EstimatedCost)
                .Take(TopOperationsLimit),
        ];

        return new QueryPlanSummary
        {
            EstimatedTotalCost = Math.Round(totalCost, 4, MidpointRounding.ToEven),
            MissingIndexes = missingIndexes,
            Warnings = warnings,
            TopOperations = [.. topOps.Select(r => new QueryPlanOperation
            {
                Operation = r.Operation,
                EstimatedCost = r.EstimatedCost,
                EstimatedRows = r.EstimatedRows,
                Object = r.Object,
            })],
        };
    }

    private static MissingIndexPayload BuildMissingIndex(XElement mi)
    {
        // MissingIndex element shape:
        //   <MissingIndexes>
        //     <MissingIndexGroup Impact="95.0">
        //       <MissingIndex Database="[AppDb]" Schema="[dbo]" Table="[Orders]">...
        // Impact lives on MissingIndexGroup (the parent of MissingIndex).
        XElement? groupEl = mi.Parent;
        string? impact = groupEl?.Attribute("Impact")?.Value;
        double? impactValue = TryParseDouble(impact);

        // Column groups: EQUALITY / INEQUALITY / INCLUDE — collect column names per group.
        List<string> eqCols = [];
        List<string> ineqCols = [];
        List<string> inclCols = [];
        foreach (XElement cg in mi.Elements(Ns + "ColumnGroup"))
        {
            string? usage = cg.Attribute("Usage")?.Value;
            List<string> target = string.Equals(usage, "EQUALITY", StringComparison.OrdinalIgnoreCase) ? eqCols
                : string.Equals(usage, "INEQUALITY", StringComparison.OrdinalIgnoreCase) ? ineqCols
                : string.Equals(usage, "INCLUDE", StringComparison.OrdinalIgnoreCase) ? inclCols
                : [];
            foreach (XElement col in cg.Elements(Ns + "Column"))
            {
                string? name = col.Attribute("Name")?.Value;
                if (!string.IsNullOrEmpty(name))
                {
                    target.Add(name);
                }
            }
        }

        return new MissingIndexPayload
        {
            Impact = impactValue ?? 0.0,
            Database = StripBrackets(mi.Attribute("Database")?.Value),
            Schema = StripBrackets(mi.Attribute("Schema")?.Value),
            Table = StripBrackets(mi.Attribute("Table")?.Value),
            EqualityColumns = eqCols.Count > 0 ? string.Join(", ", eqCols) : null,
            InequalityColumns = ineqCols.Count > 0 ? string.Join(", ", ineqCols) : null,
            IncludedColumns = inclCols.Count > 0 ? string.Join(", ", inclCols) : null,
        };
    }

    private static RelOpSummary BuildRelOpSummary(XElement relOp)
    {
        double cpu = TryParseDouble(relOp.Attribute("EstimateCPU")?.Value) ?? 0.0;
        double io = TryParseDouble(relOp.Attribute("EstimateIO")?.Value) ?? 0.0;
        double rows = TryParseDouble(relOp.Attribute("EstimateRows")?.Value) ?? 0.0;

        string? physicalOp = relOp.Attribute("PhysicalOp")?.Value;
        XElement? objectEl = relOp.Element(Ns + "Object");
        string? objectName = objectEl is null ? null : string.Join(".",
            new[] { objectEl.Attribute("Database")?.Value, objectEl.Attribute("Schema")?.Value,
                    objectEl.Attribute("Table")?.Value, objectEl.Attribute("Index")?.Value }
                .Where(s => !string.IsNullOrEmpty(s)));

        return new RelOpSummary
        {
            Operation = physicalOp ?? string.Empty,
            EstimatedCost = Math.Round(cpu + io, 4, MidpointRounding.ToEven),
            EstimatedRows = Math.Round(rows, 0, MidpointRounding.ToEven),
            Object = objectName,
        };
    }

    private static double? TryParseDouble(string? s)
    {
        if (string.IsNullOrWhiteSpace(s))
        {
            return null;
        }
        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
        {
            return v;
        }
        return null;
    }

    private static string StripBrackets(string? s)
    {
        if (string.IsNullOrEmpty(s))
        {
            return string.Empty;
        }
        return s.Trim('[', ']');
    }

    /// <summary>
    /// Converts an XML attribute name like <c>NoJoinPredicate</c> to the canonical warning
    /// name <c>NO_JOIN_PREDICATE</c> (UPPER_SNAKE_CASE).
    /// </summary>
    private static string ToWarningName(string localName)
    {
        if (string.IsNullOrEmpty(localName))
        {
            return string.Empty;
        }
        StringBuilder sb = new(localName.Length + 4);
        foreach (char c in localName)
        {
            if (char.IsUpper(c) && sb.Length > 0)
            {
                sb.Append('_');
            }
            sb.Append(char.ToUpperInvariant(c));
        }
        return sb.ToString();
    }

    private sealed record RelOpSummary
    {
        /// <summary>Physical operator name (e.g. Index Seek, Hash Match).</summary>
        public string Operation { get; init; } = string.Empty;
        /// <summary>Estimated cost (CPU + IO) for this operator.</summary>
        public double EstimatedCost { get; init; }
        /// <summary>Estimated number of rows produced by this operator.</summary>
        public double EstimatedRows { get; init; }
        /// <summary>Object reference (database.schema.table.index) when the operator accesses a physical object.</summary>
        public string? Object { get; init; }
    }
}
