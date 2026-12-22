namespace mssql_mcp.Core.Tests;

public class NameSuggestionsTests
{
    // Each use of the wrong name "id" is "table,table"; uses are separated by "|". Empty means nothing is certain.
    [Theory]
    [InlineData("SELECT f.id FROM dbo.Feature AS f", "[dbo].[Feature]")]
    [InlineData("SELECT Feature.id FROM dbo.Feature", "[dbo].[Feature]")]
    [InlineData("SELECT dbo.Feature.id FROM dbo.Feature", "[dbo].[Feature]")]
    [InlineData("SELECT id FROM \"Order Items\"", "[Order Items]")]
    [InlineData("SELECT a.id, b.id FROM A a JOIN B b ON a.x = b.x", "[A]|[B]")]
    [InlineData("SELECT id FROM A a LEFT JOIN (B b JOIN C c ON b.x = c.x) ON a.x = b.x", "[A],[B],[C]")]
    [InlineData("SELECT x.id FROM Db1.dbo.A x JOIN Db2..B y ON 1 = 1 WHERE y.id = 1", "[Db1].[dbo].[A]|[Db2]..[B]")]
    [InlineData("SELECT 1 FROM A WHERE EXISTS (SELECT 1 FROM B WHERE id = 1)", "[B],[A]")]
    [InlineData("SELECT 1 FROM A a WHERE EXISTS (SELECT 1 FROM B a WHERE a.id = 1)", "[B]")]
    // A derived table does not see its neighbours; APPLY does.
    [InlineData("SELECT 1 FROM A a JOIN (SELECT id FROM B) b ON 1 = 1", "[B]")]
    [InlineData("SELECT 1 FROM A a CROSS APPLY (SELECT a.id FROM B) b", "[A]")]
    // A CTE body is certain; the CTE itself is not.
    [InlineData("WITH c AS (SELECT id FROM A) SELECT id, c.id FROM c", "[A]")]
    [InlineData("SELECT id FROM A UNION SELECT x FROM B ORDER BY id", "[A]")]
    [InlineData("SELECT id FROM A JOIN (SELECT 1 AS x) d ON 1 = 1", "")]
    [InlineData("SELECT id FROM A CROSS APPLY dbo.F(1)", "")]
    [InlineData("SELECT id FROM #A", "")]
    [InlineData("SELECT id FROM Remote.Db.dbo.A", "")]
    [InlineData("DECLARE @t TABLE (x int); SELECT id FROM @t", "")]
    [InlineData("USE Other; SELECT id FROM A", "")]
    [InlineData("SELECT id FROM", "")]
    [InlineData("SELECT 'id' FROM A -- id", "")]
    [InlineData("UPDATE a SET id = b.id FROM A a JOIN B b ON a.x = b.x", "[A]|[B]")]
    [InlineData("UPDATE A SET x = 1 WHERE id = 1", "[A]")]
    [InlineData("DELETE FROM A OUTPUT deleted.id WHERE x = 1", "[A]")]
    [InlineData("INSERT INTO A (id) SELECT id FROM B", "[B]|[A]")]
    [InlineData("INSERT INTO A (x) OUTPUT inserted.id INTO L (id) VALUES (1)", "[A]")]
    [InlineData("MERGE A USING B ON A.id = B.id WHEN MATCHED THEN DELETE;", "")]
    public void FindColumns_ReturnsTablesOfEachUse(string sql, string expected)
    {
        IReadOnlyList<ColumnUse> uses = StatementNames.FindColumns(sql, name => name == "id");
        Assert.Equal(expected, string.Join('|', uses.Select(use => string.Join(',', use.Tables.Select(table => table.Quoted)))));
    }

    [Theory]
    [InlineData("SELECT * FROM dbo.Featur", "dbo.Featur", "[dbo].[Featur]")]
    [InlineData("SELECT * FROM A JOIN [Db].[dbo].[Fea]]tur] f ON 1 = 1", "Db.dbo.Fea]tur", "[Db].[dbo].[Fea]]tur]")]
    [InlineData("SELECT * FROM Db..Featur", "Db..Featur", "[Db]..[Featur]")]
    [InlineData("INSERT INTO Featur DEFAULT VALUES", "Featur", "[Featur]")]
    [InlineData("SELECT * FROM #t", "#t", null)]
    [InlineData("SELECT * FROM dbo.Fn(1)", "dbo.Fn", null)]
    [InlineData("EXEC('SELECT * FROM Featur')", "Featur", null)]
    public void FindTable_ReturnsTheWrongTable(string sql, string wrong, string? expected) =>
        Assert.Equal(expected, StatementNames.FindTable(sql, name => name == wrong)?.Quoted);

    [Theory]
    [InlineData("Invalid column name 'id'.", "id", true)]
    [InlineData("Ungültiger Spaltenname \"id\".", "id", true)]
    [InlineData("Nom d'objet 'dbo.x' non valide.", "dbo.x", true)]
    [InlineData("Invalid column name 'user_id'.", "id", false)]
    [InlineData("Invalid column name 'id'.", "column", false)]
    [InlineData("Invalid column name ''.", "", false)]
    public void IsQuotedIn_MatchesWholeQuotedName(string message, string name, bool expected) =>
        Assert.Equal(expected, NameLookup.IsQuotedIn(message, name));

    [Fact]
    public void Rank_OrdersByDistanceThenSchemaThenContainment()
    {
        SimilarRelations? result = NameLookup.Rank(new TableName(null, "dbo", "Orders"),
        [
            new("dbo", "CustomerOrdersArchive"), new("dbo", "Order"), new("Sales", "orders"), new("Sales", "Order"), new("dbo", "Invoice"),
        ], incomplete: false);
        Assert.NotNull(result);
        Assert.Equal(["Sales.orders", "dbo.Order", "Sales.Order", "dbo.CustomerOrdersArchive"], result.Relations.Select(r => $"{r.Schema}.{r.Name}"));
        Assert.False(result.Truncated);
        Assert.Null(NameLookup.Rank(new TableName(null, null, "Orders"), [new("dbo", "Invoice")], incomplete: false));
    }

    [Fact]
    public void Rank_CutsAtLimit()
    {
        SimilarRelations? result = NameLookup.Rank(new TableName(null, null, "Table"),
            Enumerable.Range(0, NameLookup.MaxRelations + 1).Select(i => new SimilarRelation("dbo", "Table" + (char)('a' + i))), incomplete: false);
        Assert.NotNull(result);
        Assert.Equal(NameLookup.MaxRelations, result.Relations.Count);
        Assert.True(result.Truncated);
    }

    [Fact]
    public void Bound_LimitsColumnsTablesAndBytes()
    {
        NameLookup.FoundTable small = new("dbo", "Small", ["a"], []);
        NameLookup.FoundTable many = new("dbo", "Many", [.. Enumerable.Range(0, 101).Select(i => $"c{i}")], []);
        NameLookup.FoundTable wide = new("dbo", "Wide", [.. Enumerable.Range(0, 100).Select(i => new string('x', 125) + i)], []);

        Assert.Null(NameLookup.Bound([], truncated: false));
        AvailableColumns? alone = NameLookup.Bound([many], truncated: false);
        Assert.NotNull(alone);
        Assert.Equal((100, true, false), (alone.Tables[0].Columns.Count, alone.Tables[0].Truncated, alone.Truncated));

        AvailableColumns? shared = NameLookup.Bound([wide, small], truncated: false);
        Assert.NotNull(shared);
        Assert.InRange(shared.Tables[0].Columns.Count, 1, 16);
        Assert.True(shared.Tables[0].Truncated);
        Assert.Equal(["a"], shared.Tables[1].Columns);
        Assert.False(shared.Tables[1].Truncated);

        AvailableColumns? cut = NameLookup.Bound([.. Enumerable.Repeat(small, 9)], truncated: false);
        Assert.NotNull(cut);
        Assert.Equal((8, true), (cut.Tables.Count, cut.Truncated));
    }
}
