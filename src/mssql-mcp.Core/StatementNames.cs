using System.Runtime.CompilerServices;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace mssql_mcp.Core;

/// <summary>A table or view as the statement names it.</summary>
internal sealed record TableName(string? Database, string? Schema, string Name)
{
    /// <summary>The bracketed name for <c>OBJECT_ID</c>; <c>[db]..[name]</c> when only the schema is missing.</summary>
    public string Quoted =>
        (Database is null ? string.Empty : SqlHelpers.QuoteIdentifier(Database) + ".")
        + (Schema is null ? (Database is null ? string.Empty : ".") : SqlHelpers.QuoteIdentifier(Schema) + ".")
        + SqlHelpers.QuoteIdentifier(Name);
}

/// <summary>A column name and every table it can belong to where the statement uses it.</summary>
internal sealed record ColumnUse(string Column, IReadOnlyList<TableName> Tables);

/// <summary>
/// Finds the tables behind a column or object name that SQL Server rejected. SQL Server reports the name and a line, not a
/// position, so every use of the name is collected and the catalog lookup decides which uses are wrong.
/// A use is left out when its table is not certain: CTE, derived table, function, table variable, temporary table,
/// linked server, or anything inside <c>MERGE</c>. The SQL has already passed <see cref="SqlNestingLimit"/> in the Guard
/// or <see cref="StatementClassifier"/>.
/// </summary>
internal sealed class StatementNames : TSqlFragmentVisitor
{
    private readonly Inventory _inventory;
    private readonly Func<string, bool> _isWrong;
    private readonly List<ColumnUse> _uses = [];
    private Scope? _scope;
    private bool _lateral;

    private StatementNames(Inventory inventory, Func<string, bool> isWrong)
    {
        _inventory = inventory;
        _isWrong = isWrong;
    }

    /// <summary>Returns the uses, with a certain table, of every column whose name satisfies <paramref name="isWrong"/>.</summary>
    public static IReadOnlyList<ColumnUse> FindColumns(string sql, Func<string, bool> isWrong) =>
        SqlNestingLimit.RunWithParserStack(() => CollectColumns(sql, isWrong));

    private static IReadOnlyList<ColumnUse> CollectColumns(string sql, Func<string, bool> isWrong)
    {
        if (Parse(sql) is not { } parsed)
        {
            return [];
        }
        StatementNames visitor = new(parsed.Inventory, isWrong);
        parsed.Script.Accept(visitor);
        return visitor._uses;
    }

    /// <summary>Returns the first table reference whose name, as written, satisfies <paramref name="isWrong"/>.</summary>
    public static TableName? FindTable(string sql, Func<string, bool> isWrong) =>
        SqlNestingLimit.RunWithParserStack(() => ResolveTable(sql, isWrong));

    private static TableName? ResolveTable(string sql, Func<string, bool> isWrong)
    {
        if (Parse(sql) is not { } parsed)
        {
            return null;
        }
        NamedTableReference? wrong = parsed.Inventory.Tables.Find(table =>
            isWrong(string.Join('.', table.SchemaObject.Identifiers.Select(part => part.Value))));
        return wrong is null ? null : parsed.Inventory.Resolve(wrong);
    }

    private static (TSqlFragment Script, Inventory Inventory)? Parse(string sql)
    {
        // SqlClient sessions run with QUOTED_IDENTIFIER ON.
        TSql160Parser parser = new(initialQuotedIdentifiers: true);
        using StringReader reader = new(sql);
        TSqlFragment script = parser.Parse(reader, out IList<ParseError> errors);
        if (errors.Count > 0)
        {
            return null;
        }
        Inventory inventory = new();
        script.Accept(inventory);
        // After USE, names belong to another database than the lookup connection's.
        return inventory.ChangesDatabase ? null : (script, inventory);
    }

    public override void Visit(TSqlFragment fragment) => RuntimeHelpers.EnsureSufficientExecutionStack();

    public override void ExplicitVisit(QuerySpecification node)
    {
        (Scope? outer, bool lateral) = (_scope, _lateral);
        _scope = new Scope(outer);
        _lateral = false;
        AddSources(_scope, node.FromClause);
        base.ExplicitVisit(node);
        (_scope, _lateral) = (outer, lateral);
    }

    public override void ExplicitVisit(BinaryQueryExpression node)
    {
        // ORDER BY after a set operation sees only output columns, so it has no table to suggest.
        node.FirstQueryExpression.Accept(this);
        node.SecondQueryExpression.Accept(this);
    }

    public override void ExplicitVisit(UnqualifiedJoin node)
    {
        bool lateral = _lateral;
        node.FirstTableReference.Accept(this);
        _lateral = node.UnqualifiedJoinType is UnqualifiedJoinType.CrossApply or UnqualifiedJoinType.OuterApply;
        node.SecondTableReference.Accept(this);
        _lateral = lateral;
    }

    public override void ExplicitVisit(QueryDerivedTable node)
    {
        // Only APPLY lets a derived table see the other tables of its FROM clause.
        Scope? scope = _scope;
        if (!_lateral)
        {
            _scope = scope?.Parent;
        }
        base.ExplicitVisit(node);
        _scope = scope;
    }

    public override void ExplicitVisit(UpdateSpecification node)
    {
        Scope? outer = EnterTarget(node);
        base.ExplicitVisit(node);
        _scope = outer;
    }

    public override void ExplicitVisit(DeleteSpecification node)
    {
        Scope? outer = EnterTarget(node);
        base.ExplicitVisit(node);
        _scope = outer;
    }

    public override void ExplicitVisit(AssignmentSetClause node)
    {
        if (node.Column is not null)
        {
            ResolveTargetColumn(node.Column);
        }
        node.NewValue?.Accept(this);
    }

    public override void ExplicitVisit(InsertSpecification node)
    {
        // The source query does not see the target; the column list and OUTPUT see nothing else.
        node.InsertSource?.Accept(this);
        Scope? outer = _scope;
        _scope = new Scope(outer) { Target = ToSource(node.Target) };
        foreach (ColumnReferenceExpression column in node.Columns)
        {
            ResolveTargetColumn(column);
        }
        node.OutputClause?.Accept(this);
        node.OutputIntoClause?.Accept(this);
        _scope = outer;
    }

    public override void ExplicitVisit(OutputIntoClause node)
    {
        // The INTO column list belongs to another table.
        foreach (SelectElement column in node.SelectColumns)
        {
            column.Accept(this);
        }
    }

    public override void ExplicitVisit(MergeSpecification node)
    {
    }

    public override void ExplicitVisit(ColumnReferenceExpression node)
    {
        if (node.MultiPartIdentifier?.Identifiers is not { Count: > 0 } parts || !_isWrong(parts[^1].Value))
        {
            return;
        }
        if (parts.Count == 1)
        {
            ResolveUnqualified(parts[0].Value);
        }
        else
        {
            ResolveQualified(parts[^1].Value, parts[^2].Value, parts.Count > 2 ? parts[^3].Value : null);
        }
    }

    private void ResolveUnqualified(string column)
    {
        List<TableName> tables = [];
        for (Scope? scope = _scope; scope is not null; scope = scope.Parent)
        {
            foreach (Source source in scope.Sources)
            {
                if (source.Table is null)
                {
                    return;
                }
                tables.Add(source.Table);
            }
        }
        if (tables.Count > 0)
        {
            _uses.Add(new ColumnUse(column, tables));
        }
    }

    private void ResolveQualified(string column, string qualifier, string? schema)
    {
        for (Scope? scope = _scope; scope is not null; scope = scope.Parent)
        {
            List<Source> matches = scope.Sources.FindAll(source => source.IsNamed(qualifier, schema));
            if (matches.Count == 0 && schema is null && scope.Target is not null
                && (SameName(qualifier, "inserted") || SameName(qualifier, "deleted")))
            {
                matches.Add(scope.Target);
            }
            if (matches.Count == 0)
            {
                continue;
            }
            if (matches is [{ Table: { } table }])
            {
                _uses.Add(new ColumnUse(column, [table]));
            }
            return;
        }
    }

    /// <summary>A column in <c>SET</c> or an <c>INSERT</c> list belongs to the target table only.</summary>
    private void ResolveTargetColumn(ColumnReferenceExpression node)
    {
        if (node.MultiPartIdentifier?.Identifiers is not [{ } column])
        {
            node.Accept(this);
        }
        else if (_scope?.Target?.Table is { } table && _isWrong(column.Value))
        {
            _uses.Add(new ColumnUse(column.Value, [table]));
        }
    }

    private Scope? EnterTarget(UpdateDeleteSpecificationBase node)
    {
        Scope? outer = _scope;
        _scope = new Scope(outer);
        AddSources(_scope, node.FromClause);
        Source target = ToSource(node.Target);
        // UPDATE f ... FROM Feature AS f: the target is the FROM entry with that name.
        Source? listed = node.Target is NamedTableReference { SchemaObject: { } name }
            ? _scope.Sources.Find(source => source.IsNamed(name.BaseIdentifier.Value, name.SchemaIdentifier?.Value))
            : null;
        if (listed is null)
        {
            _scope.Sources.Add(target);
        }
        _scope.Target = listed ?? target;
        return outer;
    }

    private void AddSources(Scope scope, FromClause? from)
    {
        if (from is null)
        {
            return;
        }
        foreach (TableReference table in from.TableReferences)
        {
            AddSource(scope, table);
        }
    }

    private void AddSource(Scope scope, TableReference table)
    {
        switch (table)
        {
            case JoinTableReference join:
                AddSource(scope, join.FirstTableReference);
                AddSource(scope, join.SecondTableReference);
                break;
            case JoinParenthesisTableReference parenthesis:
                AddSource(scope, parenthesis.Join);
                break;
            default:
                scope.Sources.Add(ToSource(table));
                break;
        }
    }

    private Source ToSource(TableReference table)
    {
        string? alias = (table as TableReferenceWithAlias)?.Alias?.Value;
        return table is NamedTableReference named
            ? new Source(alias ?? named.SchemaObject.BaseIdentifier.Value, alias is not null, _inventory.Resolve(named))
            : new Source(alias, HasAlias: true, Table: null);
    }

    private static bool SameName(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>One entry of a FROM clause. <see cref="Table"/> is null when it is not a certain table or view.</summary>
    private sealed record Source(string? Name, bool HasAlias, TableName? Table)
    {
        public bool IsNamed(string name, string? schema) =>
            SameName(Name, name) && (schema is null || MayBeInSchema(schema));

        /// <summary>An alias hides the schema; a table written without a schema can be in any.</summary>
        private bool MayBeInSchema(string schema) =>
            !HasAlias && (Table?.Schema is null || SameName(Table.Schema, schema));
    }

    private sealed class Scope(Scope? parent)
    {
        public Scope? Parent { get; } = parent;
        public List<Source> Sources { get; } = [];
        public Source? Target { get; set; }
    }

    /// <summary>Script-wide facts needed before scopes can be resolved.</summary>
    private sealed class Inventory : TSqlFragmentVisitor
    {
        private readonly HashSet<string> _ctes = [with(StringComparer.OrdinalIgnoreCase)];

        public List<NamedTableReference> Tables { get; } = [];
        public bool ChangesDatabase { get; private set; }

        public override void Visit(TSqlFragment fragment) => RuntimeHelpers.EnsureSufficientExecutionStack();

        public override void Visit(NamedTableReference node) => Tables.Add(node);

        public override void Visit(CommonTableExpression node) => _ctes.Add(node.ExpressionName.Value);

        public override void Visit(UseStatement node) => ChangesDatabase = true;

        public TableName? Resolve(NamedTableReference table)
        {
            SchemaObjectName name = table.SchemaObject;
            string text = name.BaseIdentifier.Value;
            bool uncertain = name.ServerIdentifier is not null
                || text.StartsWith('#')
                || (name.Identifiers.Count == 1 && _ctes.Contains(text));
            return uncertain ? null : new TableName(NullIfEmpty(name.DatabaseIdentifier), NullIfEmpty(name.SchemaIdentifier), text);
        }

        private static string? NullIfEmpty(Identifier? identifier) =>
            string.IsNullOrEmpty(identifier?.Value) ? null : identifier.Value;
    }
}
