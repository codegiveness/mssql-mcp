using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using mssql_mcp.Core;
using mssql_mcp.Core.Configuration;
using mssql_mcp.Tools.Json;

namespace mssql_mcp.Tools;

/// <summary>
/// Discovery tools that enumerate SQL Server metadata (databases, schemas, objects).
/// </summary>
[McpServerToolType]
public sealed class DatabaseTools
{
    private const string ListDatabasesSql =
        """
        SELECT name, database_id, state_desc,
               CASE WHEN name = DB_NAME() THEN CAST(1 AS bit) ELSE CAST(0 AS bit) END AS is_current
        FROM sys.databases
        WHERE database_id > 4 AND database_id < 32767
        ORDER BY is_current DESC, name
        """;

    private const string ListSchemasCurrentDbSql =
        """
        SELECT name, schema_id FROM sys.schemas ORDER BY schema_id
        """;

    // SCHEMA_ID() and SCHEMA_NAME() read the current database, so cross-database queries must join sys.schemas.
    private const string ListObjectsSqlTemplate =
        """
        SELECT TOP (@limit) o.name, s.name AS [schema], o.type_desc AS [type]
        FROM {0}sys.objects o
        JOIN {0}sys.schemas s ON s.schema_id = o.schema_id
        WHERE o.is_ms_shipped=0{1}{2}{3}
        ORDER BY s.name, o.name
        """;

    private const string GetObjectDetailsLookupSqlTemplate =
        """
        SELECT o.type, o.object_id
        FROM {0}sys.objects o
        JOIN {0}sys.schemas s ON s.schema_id = o.schema_id
        WHERE s.name=@schema AND o.name=@name{1}
        """;

    private const string ColumnsSqlTemplate =
        """
        SELECT c.name, t.name AS system_type_name, c.max_length, c.precision, c.scale, c.is_nullable, c.is_identity, c.column_id AS ordinal_position
        FROM {0}sys.columns c
        JOIN {0}sys.types t ON c.user_type_id = t.user_type_id
        WHERE c.object_id = @objectId
        ORDER BY c.column_id
        """;

    private const string ParametersSqlTemplate =
        """
        SELECT p.name, t.name AS system_type_name, p.max_length, p.precision, p.scale, p.is_output, p.parameter_id, p.default_value
        FROM {0}sys.parameters p
        JOIN {0}sys.types t ON p.user_type_id = t.user_type_id
        WHERE p.object_id = @objectId
        ORDER BY p.parameter_id
        """;

    private const string IndexesSqlTemplate =
        """
        SELECT name, type_desc, is_unique, is_primary_key
        FROM {0}sys.indexes
        WHERE object_id = @objectId
        ORDER BY index_id
        """;

    private const string TriggersSqlTemplate =
        """
        SELECT name, type_desc
        FROM {0}sys.triggers
        WHERE parent_id = @objectId
        ORDER BY name
        """;

    // One row per key column, CHECK or DEFAULT constraint. Foreign keys have their own section.
    private const string ConstraintsSqlTemplate =
        """
        SELECT x.name, x.type, x.[column], x.ordinal, x.definition, x.is_disabled
        FROM (
            SELECT k.name, CASE k.type WHEN 'PK' THEN 'PRIMARY_KEY' ELSE 'UNIQUE' END AS type, c.name AS [column],
                CAST(ic.key_ordinal AS int) AS ordinal, CAST(NULL AS nvarchar(max)) AS definition, i.is_disabled
            FROM {0}sys.key_constraints k
            JOIN {0}sys.indexes i ON i.object_id = k.parent_object_id AND i.index_id = k.unique_index_id
            JOIN {0}sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.key_ordinal > 0
            JOIN {0}sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
            WHERE k.parent_object_id = @objectId
            UNION ALL
            SELECT ck.name, 'CHECK', c.name, NULL, ck.definition, ck.is_disabled
            FROM {0}sys.check_constraints ck
            LEFT JOIN {0}sys.columns c ON c.object_id = ck.parent_object_id AND c.column_id = ck.parent_column_id
            WHERE ck.parent_object_id = @objectId
            UNION ALL
            SELECT d.name, 'DEFAULT', c.name, NULL, d.definition, CAST(0 AS bit)
            FROM {0}sys.default_constraints d
            JOIN {0}sys.columns c ON c.object_id = d.parent_object_id AND c.column_id = d.parent_column_id
            WHERE d.parent_object_id = @objectId
        ) x
        ORDER BY CASE x.type WHEN 'PRIMARY_KEY' THEN 0 WHEN 'UNIQUE' THEN 1 WHEN 'CHECK' THEN 2 ELSE 3 END, x.name, x.ordinal
        """;

    // One row per column pair. A self-reference is outgoing only.
    private const string ForeignKeysSqlTemplate =
        """
        SELECT fk.name, CASE WHEN fk.parent_object_id = @objectId THEN 'outgoing' ELSE 'incoming' END AS direction,
            fkc.constraint_column_id AS ordinal,
            ps.name AS [schema], pt.name AS [table], pc.name AS [column],
            rs.name AS referenced_schema, rt.name AS referenced_table, rc.name AS referenced_column,
            fk.delete_referential_action_desc AS on_delete, fk.update_referential_action_desc AS on_update,
            fk.is_disabled, fk.is_not_trusted
        FROM {0}sys.foreign_keys fk
        JOIN {0}sys.foreign_key_columns fkc ON fkc.constraint_object_id = fk.object_id
        JOIN {0}sys.tables pt ON pt.object_id = fk.parent_object_id
        JOIN {0}sys.schemas ps ON ps.schema_id = pt.schema_id
        JOIN {0}sys.columns pc ON pc.object_id = fkc.parent_object_id AND pc.column_id = fkc.parent_column_id
        JOIN {0}sys.tables rt ON rt.object_id = fk.referenced_object_id
        JOIN {0}sys.schemas rs ON rs.schema_id = rt.schema_id
        JOIN {0}sys.columns rc ON rc.object_id = fkc.referenced_object_id AND rc.column_id = fkc.referenced_column_id
        WHERE fk.parent_object_id = @objectId OR fk.referenced_object_id = @objectId
        ORDER BY direction DESC, ps.name, pt.name, fk.name, fkc.constraint_column_id
        """;

    // SQL Server returns NULL both for an encrypted module and without VIEW DEFINITION; the two are not distinguished.
    private const string DefinitionSqlTemplate =
        """
        SELECT m.definition,
            CASE WHEN m.definition IS NULL THEN 'Not available: the module is encrypted, is a CLR module, or the login lacks VIEW DEFINITION.' END AS note
        FROM {0}sys.objects o
        LEFT JOIN {0}sys.sql_modules m ON m.object_id = o.object_id
        WHERE o.object_id = @objectId
        """;

    private const int DefaultObjectLimit = 1000;
    private const int MaxObjectLimit = 5000;

    private readonly ISqlExecutor _executor;
    private readonly MssqlMcpOptions _options;
    private readonly ILogger<DatabaseTools> _logger;

    public DatabaseTools(ISqlExecutor executor, IOptions<MssqlMcpOptions> options, ILogger<DatabaseTools> logger)
    {
        ArgumentNullException.ThrowIfNull(executor);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);
        _executor = executor;
        _options = options.Value;
        _logger = logger;
    }

    /// <summary>
    /// Lists all user databases on the SQL Server, marking the current one with is_current.
    /// Excludes system databases (master, tempdb, model, msdb) and mssqlsystemresource.
    /// </summary>
    [McpServerTool(Name = "list_databases", Title = "List databases", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("Lists all user databases on the SQL Server, marking the current one with is_current. Excludes system databases (master, tempdb, model, msdb) and mssqlsystemresource.")]
    public async Task<CallToolResult> ListDatabases(CancellationToken ct)
    {
        _logger.LogInformation("[tool] list_databases invoked");
        List<Dictionary<string, object?>> rows;
        bool isTruncated;
        try
        {
            SqlQueryResult result = await _executor.ExecuteQueryAsync(ListDatabasesSql, _options.MaxResultBytes, ct).ConfigureAwait(false);
            rows = result.Rows;
            isTruncated = result.IsTruncated;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            _logger.LogError("[timeout] list_databases exceeded {Timeout}s command timeout", _options.QueryTimeout);
            return ToolErrors.Timeout(_options.QueryTimeout);
        }
        catch (SqlException ex)
        {
            _logger.LogError("[sql] list_databases failed: {Message} (code {Number}, severity {Severity})", ex.Message, ex.Number, ex.Class);
            return ToolErrors.SqlErrorOrConnection(ex);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[internal] list_databases unhandled exception: {Type}: {Message}", ex.GetType().Name, ex.Message);
            return ToolErrors.Internal(ex);
        }

        _logger.LogInformation("[tool] list_databases returned {Count} databases", rows.Count);
        return ToolErrors.SuccessWithByteCap(rows, _options.MaxResultBytes, _logger, isTruncated);
    }

    /// <summary>
    /// Lists all schemas in the current or specified database, including system schemas.
    /// Sorted by schema_id (dbo first).
    /// </summary>
    [McpServerTool(Name = "list_schemas", Title = "List schemas", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("Lists all schemas in the current or specified database, including system schemas. Sorted by schema_id (dbo first).")]
    public async Task<CallToolResult> ListSchemas(
        [Description("Database name. Defaults to the current database."), Optional, DefaultParameterValue(null)] string? database,
        CancellationToken ct)
    {
        _logger.LogInformation("[tool] list_schemas invoked (database={Database})", database ?? "<current>");

        string dbPrefix;
        if (database is not null)
        {
            DatabaseValidationResult? validation = await TryValidateDatabaseAsync(database, ct).ConfigureAwait(false);
            if (validation is null)
            {
                return ToolErrors.Timeout(_options.QueryTimeout);
            }
            if (validation is { Valid: false, Error: not null })
            {
                return ToolErrors.ConnectionError(validation.Error);
            }
            dbPrefix = SqlHelpers.QuoteIdentifier(database) + ".";
        }
        else
        {
            dbPrefix = string.Empty;
        }

        string sql = string.IsNullOrEmpty(dbPrefix)
            ? ListSchemasCurrentDbSql
            : $"SELECT name, schema_id FROM {dbPrefix}sys.schemas ORDER BY schema_id";

        List<Dictionary<string, object?>> rows;
        bool isTruncated;
        try
        {
            SqlQueryResult result = await _executor.ExecuteQueryAsync(sql, _options.MaxResultBytes, ct).ConfigureAwait(false);
            rows = result.Rows;
            isTruncated = result.IsTruncated;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            _logger.LogError("[timeout] list_schemas exceeded {Timeout}s command timeout", _options.QueryTimeout);
            return ToolErrors.Timeout(_options.QueryTimeout);
        }
        catch (SqlException ex)
        {
            _logger.LogError("[sql] list_schemas failed: {Message} (code {Number})", ex.Message, ex.Number);
            return ToolErrors.SqlErrorOrConnection(ex);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[internal] list_schemas unhandled exception: {Type}: {Message}", ex.GetType().Name, ex.Message);
            return ToolErrors.Internal(ex);
        }

        _logger.LogInformation("[tool] list_schemas returned {Count} schemas", rows.Count);
        return ToolErrors.SuccessWithByteCap(rows, _options.MaxResultBytes, _logger, isTruncated);
    }

    /// <summary>
    /// Lists user objects (excludes system-shipped) in the current or specified database.
    /// Filter by schema, type and a literal part of the name. Defaults to 1000 rows.
    /// </summary>
    [McpServerTool(Name = "list_objects", Title = "List objects", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("Lists user objects (excludes system-shipped) in the current or specified database. Filter by schema, type and part of the name. Defaults to 1000 rows.")]
    public async Task<CallToolResult> ListObjects(
        [Description("Database name. Defaults to current."), Optional, DefaultParameterValue(null)] string? database,
        [Description("Schema name to filter by. Null = all schemas."), Optional, DefaultParameterValue(null)] string? schema,
        [Description("Object type filter: TABLE, VIEW, PROCEDURE, or FUNCTION. Null = all types."), Optional, DefaultParameterValue(null)] string? type,
        [Description("Maximum rows to return (default 1000, max 5000).")] int? limit = null,
        [Description("Text the object name must contain. Literal, not a LIKE pattern; letter case follows the database collation. Null = all names.")] string? search = null,
        CancellationToken ct = default)
    {
        _logger.LogInformation("[tool] list_objects invoked (database={Database}, schema={Schema}, type={Type}, limit={Limit})",
            database ?? "<current>", schema ?? "<all>", type ?? "<all>", limit);

        string dbPrefix;
        if (database is not null)
        {
            DatabaseValidationResult? validation = await TryValidateDatabaseAsync(database, ct).ConfigureAwait(false);
            if (validation is null)
            {
                return ToolErrors.Timeout(_options.QueryTimeout);
            }
            if (validation is { Valid: false, Error: not null })
            {
                return ToolErrors.ConnectionError(validation.Error);
            }
            dbPrefix = SqlHelpers.QuoteIdentifier(database) + ".";
        }
        else
        {
            dbPrefix = string.Empty;
        }

        int clampedLimit = ClampLimit(limit, DefaultObjectLimit, MaxObjectLimit);
        string typeFilter = BuildTypeFilter(type);
        string schemaFilter = schema is null ? string.Empty : " AND s.name=@schema";

        // CHARINDEX is literal, so %, _ and [ need no escaping.
        string searchFilter = string.IsNullOrEmpty(search) ? string.Empty : " AND CHARINDEX(@search, o.name) > 0";

        string sql = string.Format(CultureInfo.InvariantCulture, ListObjectsSqlTemplate, dbPrefix, schemaFilter, typeFilter, searchFilter);

        Dictionary<string, object> parameters = new() { ["limit"] = clampedLimit };
        if (schema is not null)
        {
            parameters["schema"] = schema;
        }
        if (!string.IsNullOrEmpty(search))
        {
            parameters["search"] = search;
        }

        List<Dictionary<string, object?>> rows;
        bool isTruncated;
        try
        {
            SqlQueryResult result = await _executor.ExecuteQueryAsync(sql, parameters, _options.MaxResultBytes, ct).ConfigureAwait(false);
            rows = result.Rows;
            isTruncated = result.IsTruncated;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            _logger.LogError("[timeout] list_objects exceeded {Timeout}s command timeout", _options.QueryTimeout);
            return ToolErrors.Timeout(_options.QueryTimeout);
        }
        catch (SqlException ex)
        {
            _logger.LogError("[sql] list_objects failed: {Message} (code {Number})", ex.Message, ex.Number);
            return ToolErrors.SqlErrorOrConnection(ex);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[internal] list_objects unhandled exception: {Type}: {Message}", ex.GetType().Name, ex.Message);
            return ToolErrors.Internal(ex);
        }

        List<object> payload = [with(rows.Count + 1)];
        if (rows.Count == clampedLimit)
        {
            payload.Add(new TruncationNotice
            {
                Truncated = true,
                Returned = clampedLimit,
                Note = "Results truncated. Refine schema/type/search filters or raise limit.",
            });
        }
        foreach (Dictionary<string, object?> row in rows)
        {
            payload.Add(row);
        }

        _logger.LogInformation("[tool] list_objects returned {Count} objects (truncated={Truncated})",
            rows.Count, rows.Count == clampedLimit);
        return ToolErrors.SuccessWithByteCap(payload, _options.MaxResultBytes, _logger, isTruncated);
    }

    /// <summary>
    /// Returns detailed metadata for a specific object: columns (tables/views), parameters
    /// (procedures/functions), indexes (tables), triggers; or one <paramref name="section"/> instead.
    /// Returns OBJECT_NOT_FOUND if the object doesn't exist.
    /// </summary>
    [McpServerTool(Name = "get_object_details", Title = "Get object details", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("Returns detailed metadata for a specific object: columns (tables/views), parameters (procedures/functions), indexes (tables), triggers. Set section for foreign keys (how tables join), constraints, or the SQL definition of a view, procedure or function instead. Returns OBJECT_NOT_FOUND if the object doesn't exist.")]
    public async Task<CallToolResult> GetObjectDetails(
        [Description("Database name. Defaults to current."), Optional, DefaultParameterValue(null)] string? database,
        [Description("Schema name (e.g. 'dbo').")] string schema,
        [Description("Object name (e.g. 'Orders').")] string name,
        [Description("Object type filter: TABLE, VIEW, PROCEDURE, or FUNCTION. Null = auto-detect."), Optional, DefaultParameterValue(null)] string? type,
        [Description("Return one section instead: foreign_keys (tables, both directions), constraints (tables: primary key, unique, check, default), or definition (views, procedures, functions). Null = columns, parameters, indexes and triggers.")] string? section = null,
        CancellationToken ct = default)
    {
        _logger.LogInformation("[tool] get_object_details invoked (database={Database}, schema={Schema}, name={Name}, type={Type}, section={Section})",
            database ?? "<current>", schema, name, type ?? "<auto>", section ?? "<default>");

        string? sectionTemplate = section?.ToUpperInvariant() switch
        {
            null => null,
            "FOREIGN_KEYS" => ForeignKeysSqlTemplate,
            "CONSTRAINTS" => ConstraintsSqlTemplate,
            "DEFINITION" => DefinitionSqlTemplate,
            _ => throw new McpException("Unknown section. Use foreign_keys, constraints or definition, or omit it."),
        };

        string dbPrefix;
        if (database is not null)
        {
            DatabaseValidationResult? validation = await TryValidateDatabaseAsync(database, ct).ConfigureAwait(false);
            if (validation is null)
            {
                return ToolErrors.Timeout(_options.QueryTimeout);
            }
            if (validation is { Valid: false, Error: not null })
            {
                return ToolErrors.ConnectionError(validation.Error);
            }
            dbPrefix = SqlHelpers.QuoteIdentifier(database) + ".";
        }
        else
        {
            dbPrefix = string.Empty;
        }

        string typeFilter = type is null ? string.Empty : BuildTypeFilter(type);
        string lookupSql = string.Format(CultureInfo.InvariantCulture, GetObjectDetailsLookupSqlTemplate, dbPrefix, typeFilter);

        Dictionary<string, object> lookupParams = new() { ["schema"] = schema, ["name"] = name };

        List<Dictionary<string, object?>> lookupRows;
        List<Dictionary<string, object?>> detailRows = [];
        bool isTruncated = false;
        try
        {
            lookupRows = (await _executor.ExecuteQueryAsync(lookupSql, lookupParams, 0, ct).ConfigureAwait(false)).Rows;

            if (lookupRows.Count == 0)
            {
                return ToolErrors.ObjectNotFoundError(database, schema, name, type);
            }

            string typeChar = lookupRows[0].TryGetValue("type", out object? t) && t is string tv ? tv.Trim() : string.Empty;
            long objectId = lookupRows[0].TryGetValue("object_id", out object? oid) ? oid switch { long l => l, int i => i, _ => 0L } : 0L;

            string columnsSql = string.Format(CultureInfo.InvariantCulture, ColumnsSqlTemplate, dbPrefix);
            string parametersSql = string.Format(CultureInfo.InvariantCulture, ParametersSqlTemplate, dbPrefix);
            string indexesSql = string.Format(CultureInfo.InvariantCulture, IndexesSqlTemplate, dbPrefix);
            string triggersSql = string.Format(CultureInfo.InvariantCulture, TriggersSqlTemplate, dbPrefix);

            Dictionary<string, object> detailParams = new() { ["objectId"] = objectId };

            if (sectionTemplate is not null)
            {
                bool needsTable = !ReferenceEquals(sectionTemplate, DefinitionSqlTemplate);
                if (needsTable != (typeChar == "U"))
                {
                    throw new McpException(needsTable
                        ? "This section applies to tables only."
                        : "The definition section applies to views, procedures and functions. For a table, use the default output, constraints and foreign_keys.");
                }
                string sectionSql = string.Format(CultureInfo.InvariantCulture, sectionTemplate, dbPrefix);
                SqlQueryResult result = await _executor.ExecuteQueryAsync(sectionSql, detailParams, _options.MaxResultBytes, ct).ConfigureAwait(false);
                _logger.LogInformation("[tool] get_object_details returned {Count} section rows", result.Rows.Count);
                return ToolErrors.SuccessWithByteCap(result.Rows, _options.MaxResultBytes, _logger, result.IsTruncated);
            }

            if (typeChar == "U" || typeChar == "V")
            {
                SqlQueryResult cols = await _executor.ExecuteQueryAsync(columnsSql, detailParams, _options.MaxResultBytes, ct).ConfigureAwait(false);
                detailRows.AddRange(cols.Rows);
                isTruncated |= cols.IsTruncated;
            }

            if (typeChar == "P" || typeChar == "PC" || typeChar == "FN" || typeChar == "IF" || typeChar == "TF" || typeChar == "FS" || typeChar == "FT")
            {
                SqlQueryResult pars = await _executor.ExecuteQueryAsync(parametersSql, detailParams, _options.MaxResultBytes, ct).ConfigureAwait(false);
                detailRows.AddRange(pars.Rows);
                isTruncated |= pars.IsTruncated;
            }

            if (typeChar == "U")
            {
                SqlQueryResult idx = await _executor.ExecuteQueryAsync(indexesSql, detailParams, _options.MaxResultBytes, ct).ConfigureAwait(false);
                detailRows.AddRange(idx.Rows);
                isTruncated |= idx.IsTruncated;

                SqlQueryResult trg = await _executor.ExecuteQueryAsync(triggersSql, detailParams, _options.MaxResultBytes, ct).ConfigureAwait(false);
                detailRows.AddRange(trg.Rows);
                isTruncated |= trg.IsTruncated;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            _logger.LogError("[timeout] get_object_details exceeded {Timeout}s command timeout", _options.QueryTimeout);
            return ToolErrors.Timeout(_options.QueryTimeout);
        }
        catch (SqlException ex)
        {
            _logger.LogError("[sql] get_object_details failed: {Message} (code {Number})", ex.Message, ex.Number);
            return ToolErrors.SqlErrorOrConnection(ex);
        }
        catch (Exception ex) when (ex is not McpException)
        {
            _logger.LogError(ex, "[internal] get_object_details unhandled exception: {Type}: {Message}", ex.GetType().Name, ex.Message);
            return ToolErrors.Internal(ex);
        }

        _logger.LogInformation("[tool] get_object_details returned {Count} detail rows", detailRows.Count);
        return ToolErrors.SuccessWithByteCap(detailRows, _options.MaxResultBytes, _logger, isTruncated);
    }

    private async Task<DatabaseValidationResult?> TryValidateDatabaseAsync(string database, CancellationToken ct)
    {
        try
        {
            return await SqlHelpers.ValidateDatabaseAsync(_executor, database, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    private static int ClampLimit(int? limit, int defaultLimit, int maxLimit)
    {
        if (limit is null)
        {
            return defaultLimit;
        }
        if (limit < 1)
        {
            return 1;
        }
        if (limit > maxLimit)
        {
            return maxLimit;
        }
        return limit.Value;
    }

    private static string BuildTypeFilter(string? type)
    {
        return type?.ToUpperInvariant() switch
        {
            "TABLE" => " AND type='U'",
            "VIEW" => " AND type='V'",
            "PROCEDURE" => " AND type IN ('P','PC')",
            "FUNCTION" => " AND type IN ('FN','IF','TF','FS','FT')",
            _ => string.Empty,
        };
    }
}
