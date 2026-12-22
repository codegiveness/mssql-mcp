using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace mssql_mcp.Core;

/// <summary>Real names to add to a wrong-name SQL error. Identifiers only, never data. At most one property is set.</summary>
public sealed record NameSuggestions(AvailableColumns? AvailableColumns, SimilarRelations? SimilarRelations);

/// <summary>Columns of the tables a wrong column name can refer to.</summary>
public sealed record AvailableColumns(IReadOnlyList<TableColumns> Tables, bool Truncated);

/// <summary>One table's columns in ordinal order.</summary>
public sealed record TableColumns(string Schema, string Table, IReadOnlyList<string> Columns, bool Truncated);

/// <summary>Tables, views and synonyms whose name resembles a wrong object name, closest first.</summary>
public sealed record SimilarRelations(IReadOnlyList<SimilarRelation> Relations, bool Truncated);

/// <summary>An existing table, view or synonym.</summary>
public sealed record SimilarRelation(string Schema, string Name);

/// <summary>
/// Looks up real names after SQL Server rejects a column (207) or object (208) name in the caller's own batch.
/// Catalog views return only what the login may see (SQL Server metadata visibility).
/// </summary>
internal static class NameLookup
{
    public const int DeadlineMilliseconds = 1500;
    internal const int MaxTables = 8;
    internal const int MaxColumnsPerTable = 100;
    internal const int MaxRelations = 10;
    private const int InvalidColumn = 207;
    private const int InvalidObject = 208;
    private const int MaxLookupTables = 32;
    private const int MaxCandidates = 5000;
    private const int MaxNameBytes = 4096;
    private const string LockTimeout = "SET LOCK_TIMEOUT 1000;\n";

    /// <summary>True for a wrong column or object name that was not raised inside a procedure, function, view or trigger.</summary>
    public static bool Applies(SqlException failure) => failure.Errors.Count > 0 && Applies(failure.Errors[0]);

    private static bool Applies(SqlError error) =>
        error.Number is InvalidColumn or InvalidObject && string.IsNullOrEmpty(error.Procedure);

    public static async Task<NameSuggestions?> FindAsync(SqlConnection connection, SqlException failure, string sql, CancellationToken ct)
    {
        SqlError first = failure.Errors[0];
        if (first.Number == InvalidObject)
        {
            return StatementNames.FindTable(sql, name => IsQuotedIn(first.Message, name)) is { } wrong
                && await FindRelationsAsync(connection, wrong, ct).ConfigureAwait(false) is { } relations
                    ? new NameSuggestions(null, relations)
                    : null;
        }

        // SQL Server reports every wrong column of a statement in one exception.
        string[] messages = [.. failure.Errors.Cast<SqlError>()
            .Where(error => error.Number == InvalidColumn && Applies(error))
            .Select(error => error.Message)
            .Distinct()];
        IReadOnlyList<ColumnUse> uses = StatementNames.FindColumns(sql, name => Array.Exists(messages, message => IsQuotedIn(message, name)));
        return await FindColumnsAsync(connection, uses, ct).ConfigureAwait(false) is { } columns
            ? new NameSuggestions(columns, null)
            : null;
    }

    /// <summary>
    /// True when <paramref name="message"/> contains <paramref name="name"/> in quotes. The message language follows the
    /// login, so its wording and quote style vary; the name does not.
    /// </summary>
    internal static bool IsQuotedIn(string message, string name)
    {
        if (name.Length == 0)
        {
            return false;
        }
        for (int at = message.IndexOf(name, StringComparison.Ordinal); at >= 0; at = message.IndexOf(name, at + 1, StringComparison.Ordinal))
        {
            int end = at + name.Length;
            if (at > 0 && end < message.Length && IsQuote(message[at - 1]) && IsQuote(message[end]))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsQuote(char c) => c is '\'' or '"' or '«' or '»' or '“' or '”' or '„' or '‘' or '’';

    private static async Task<AvailableColumns?> FindColumnsAsync(SqlConnection connection, IReadOnlyList<ColumnUse> uses, CancellationToken ct)
    {
        Dictionary<TableName, int> tables = [];
        List<string> names = [];
        List<ColumnUse> kept = [];
        bool truncated = false;
        foreach (ColumnUse use in uses)
        {
            TableName[] added = [.. use.Tables.Distinct().Where(table => !tables.ContainsKey(table))];
            if (tables.Count + added.Length > MaxLookupTables)
            {
                truncated = true;
                continue;
            }
            foreach (TableName table in added)
            {
                tables.Add(table, tables.Count);
            }
            if (!names.Contains(use.Column))
            {
                names.Add(use.Column);
            }
            kept.Add(use);
        }
        if (kept.Count == 0)
        {
            return null;
        }

        FoundTable?[] found = new FoundTable?[tables.Count];
        await using SqlCommand command = BuildColumnsCommand(connection, tables, names);
        await using (SqlDataReader reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                FoundTable table = found[reader.GetInt32(0)] ??= new FoundTable(reader.GetString(1), reader.GetString(2), [], []);
                if (table.Columns.Count <= MaxColumnsPerTable)
                {
                    table.Columns.Add(reader.GetString(3));
                }
                if (!reader.IsDBNull(4))
                {
                    table.Matches.Add(names[reader.GetInt32(4)]);
                }
            }
        }

        // Two spellings of one table (T, dbo.T) are listed once.
        Dictionary<(string, string, string?), FoundTable> wrong = [];
        foreach (ColumnUse use in kept)
        {
            // The use is valid when a table has the column, and uncertain when a table is not visible.
            if (use.Tables.Any(table => found[tables[table]] is not { } known || known.Matches.Contains(use.Column)))
            {
                continue;
            }
            foreach (TableName table in use.Tables)
            {
                FoundTable known = found[tables[table]]!;
                wrong.TryAdd((known.Schema, known.Name, table.Database), known);
            }
        }
        return Bound([.. wrong.Values], truncated);
    }

    private static SqlCommand BuildColumnsCommand(SqlConnection connection, Dictionary<TableName, int> tables, List<string> names)
    {
        SqlCommand command = new() { Connection = connection };
        StringBuilder match = new("CASE c.name");
        for (int i = 0; i < names.Count; i++)
        {
            match.Append(CultureInfo.InvariantCulture, $" WHEN @c{i} THEN {i}");
            command.Parameters.Add(new SqlParameter($"@c{i}", System.Data.SqlDbType.NVarChar, 128) { Value = names[i] });
        }
        match.Append(" END");

        // Database names cannot be parameters; QuoteIdentifier is the injection barrier, as in the discovery tools.
        // The all_* views include system objects, whose column names agents often guess.
        StringBuilder sql = new(LockTimeout);
        foreach ((TableName table, int i) in tables)
        {
            string db = table.Database is null ? string.Empty : SqlHelpers.QuoteIdentifier(table.Database) + ".";
            sql.Append(i == 0 ? string.Empty : "UNION ALL\n");
            sql.Append(CultureInfo.InvariantCulture, $"""
                SELECT {i} AS t, s.name COLLATE DATABASE_DEFAULT AS s, o.name COLLATE DATABASE_DEFAULT AS o,
                    c.name COLLATE DATABASE_DEFAULT AS c, {match} AS m, c.column_id AS n
                FROM {db}sys.all_objects o
                JOIN {db}sys.schemas s ON s.schema_id = o.schema_id
                JOIN {db}sys.all_columns c ON c.object_id = o.object_id
                WHERE o.object_id = OBJECT_ID(@t{i}) AND o.type IN ('U', 'V', 'S')

                """);
            command.Parameters.Add(new SqlParameter($"@t{i}", System.Data.SqlDbType.NVarChar, 1035) { Value = table.Quoted });
        }
        sql.Append("ORDER BY t, n");
        command.CommandText = sql.ToString();
        return command;
    }

    /// <summary>Applies the size limits. Every table gets an equal share of the byte budget, so a wide table cannot hide the others.</summary>
    internal static AvailableColumns? Bound(IReadOnlyList<FoundTable> tables, bool truncated)
    {
        if (tables.Count == 0)
        {
            return null;
        }
        int count = Math.Min(tables.Count, MaxTables);
        List<TableColumns> bounded = [with(capacity: count)];
        for (int i = 0; i < count; i++)
        {
            FoundTable table = tables[i];
            int budget = (MaxNameBytes / count) - JsonBytes(table.Schema) - JsonBytes(table.Name);
            int kept = 0;
            while (kept < table.Columns.Count && kept < MaxColumnsPerTable && (budget -= JsonBytes(table.Columns[kept])) >= 0)
            {
                kept++;
            }
            bounded.Add(new TableColumns(table.Schema, table.Name, table.Columns.GetRange(0, kept), kept < table.Columns.Count));
        }
        return new AvailableColumns(bounded, truncated || tables.Count > MaxTables);
    }

    private static int JsonBytes(string name) => JsonEncodedText.Encode(name).EncodedUtf8Bytes.Length + 3;

    private static async Task<SimilarRelations?> FindRelationsAsync(SqlConnection connection, TableName wrong, CancellationToken ct)
    {
        string db = wrong.Database is null ? string.Empty : SqlHelpers.QuoteIdentifier(wrong.Database) + ".";
        // System views are searched only for a system-looking name. The closest lengths come first, so the candidate limit
        // drops the least similar names.
        await using SqlCommand command = new($"""
            {LockTimeout}SELECT TOP (@limit) s.name, o.name
            FROM {db}sys.all_objects o JOIN {db}sys.schemas s ON s.schema_id = o.schema_id
            WHERE o.type IN ('U', 'V', 'SN') AND (o.is_ms_shipped = 0 OR (@system = 1 AND o.type = 'V'))
            ORDER BY ABS(LEN(o.name) - LEN(@name))
            """, connection);
        command.Parameters.Add(new SqlParameter("@limit", System.Data.SqlDbType.Int) { Value = MaxCandidates + 1 });
        command.Parameters.Add(new SqlParameter("@system", System.Data.SqlDbType.Bit) { Value = IsSystemLike(wrong) });
        command.Parameters.Add(new SqlParameter("@name", System.Data.SqlDbType.NVarChar, 128) { Value = wrong.Name });

        List<SimilarRelation> candidates = [];
        await using (SqlDataReader reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                candidates.Add(new SimilarRelation(reader.GetString(0), reader.GetString(1)));
            }
        }
        return Rank(wrong, candidates, incomplete: candidates.Count > MaxCandidates);
    }

    private static bool IsSystemLike(TableName name) =>
        string.Equals(name.Schema, "sys", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name.Schema, "INFORMATION_SCHEMA", StringComparison.OrdinalIgnoreCase)
        || name.Name.StartsWith("dm_", StringComparison.OrdinalIgnoreCase);

    internal static SimilarRelations? Rank(TableName wrong, IEnumerable<SimilarRelation> candidates, bool incomplete)
    {
        string name = wrong.Name.ToUpperInvariant();
        SimilarRelation[] ranked = [.. candidates
            .Select(candidate => (Candidate: candidate, Score: Score(name, candidate.Name.ToUpperInvariant())))
            .Where(item => item.Score >= 0)
            .OrderBy(item => item.Score)
            .ThenBy(item => !string.Equals(item.Candidate.Schema, wrong.Schema ?? "dbo", StringComparison.OrdinalIgnoreCase))
            .ThenBy(item => item.Candidate.Schema, StringComparer.Ordinal)
            .ThenBy(item => item.Candidate.Name, StringComparer.Ordinal)
            .Select(item => item.Candidate)
            .Take(MaxRelations + 1)];
        if (ranked.Length == 0)
        {
            return null;
        }
        bool cut = ranked.Length > MaxRelations;
        return new SimilarRelations(cut ? ranked[..MaxRelations] : ranked, cut || incomplete);
    }

    /// <summary>
    /// 0 for the same name (another schema or letter case), then the edit distance up to a third of the longer name, then
    /// containment of a name of four or more characters. -1 means not similar.
    /// </summary>
    private static int Score(string wrong, string candidate)
    {
        int shorter = Math.Min(wrong.Length, candidate.Length);
        int longer = Math.Max(wrong.Length, candidate.Length);
        int limit = Math.Min(Math.Max(1, longer / 3), shorter - 1);
        if (wrong == candidate)
        {
            return 0;
        }
        if (longer - shorter <= limit && Distance(wrong, candidate) is int distance && distance <= limit)
        {
            return distance;
        }
        bool contains = shorter >= 4
            && (wrong.Contains(candidate, StringComparison.Ordinal) || candidate.Contains(wrong, StringComparison.Ordinal));
        return contains ? 1000 + longer - shorter : -1;
    }

    /// <summary>Levenshtein distance. Catalog names have at most 128 characters, so the stack buffer stays small.</summary>
    private static int Distance(string wrong, string candidate)
    {
        Span<int> row = stackalloc int[candidate.Length + 1];
        for (int j = 0; j < row.Length; j++)
        {
            row[j] = j;
        }
        for (int i = 1; i <= wrong.Length; i++)
        {
            int diagonal = row[0];
            row[0] = i;
            for (int j = 1; j < row.Length; j++)
            {
                int substitution = diagonal + (wrong[i - 1] == candidate[j - 1] ? 0 : 1);
                diagonal = row[j];
                row[j] = Math.Min(substitution, Math.Min(row[j], row[j - 1]) + 1);
            }
        }
        return row[^1];
    }

    /// <summary>A visible table, its first columns, and which of the wrong names it does have.</summary>
    internal sealed record FoundTable(string Schema, string Name, List<string> Columns, HashSet<string> Matches);
}
