using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Plugin.DataExplorer.Mssql;
using Qodalis.Server.Services;
using Qodalis.Server.Services.DataExplorerPolicyParts;
using L = Qodalis.Server.Abstractions.DataExplorer.DataExplorerLanguage;
using P = Qodalis.Server.Services.DataExplorerPolicy;

namespace Qodalis.Server.Tests;

// The follow-up 4 of the second verification (web-cli .superpowers/sdd/2026-12-26-data-explorer-workbench/final/fix-node.md), ported from
// the Node server's tests: a numeric literal is one literal, the qualifier dot, document parents and quoted rules, the statement kind
// of a dialect. The decisions of the shared vectors run in DataExplorerVectorTests.
public class DataExplorerFollowup4Tests
{
    private static List<SqlToken> Tokens(string sql) => SqlLexer.Tokenize(sql, SqlLexer.ReadingFor(DataExplorerDialect.Mssql));

    [Theory]
    [InlineData("SELECT 1.5 DELETE FROM t")]
    [InlineData("SELECT 1. DELETE FROM t")]
    [InlineData("SELECT .5 DELETE FROM t")]
    [InlineData("SELECT $1.5 DELETE FROM t")]
    [InlineData("SELECT 1e5 DELETE FROM t")]
    [InlineData("SELECT 1.5E-3 DELETE FROM t")]
    [InlineData("SELECT 0x1F DELETE FROM t")]
    [InlineData("SELECT a FROM t WHERE x > 0.5 DELETE FROM t")]
    public void ANumberIsOneLiteralSoTheStatementAfterItIsFound(string sql)
    {
        var tokens = Tokens(sql);
        // No `.` is left over and DELETE follows a literal
        Assert.DoesNotContain(tokens, t => t.Kind == SqlTokenKind.Punct && t.Value == ".");
        var delete = tokens.First(t => t.Value == "DELETE");
        Assert.True(delete.LiteralBefore);
        Assert.Equal(DataExplorerStatementKind.OtherWrite, P.StatementKind(L.Sql, sql));
        Assert.NotNull(P.ReadOnlyError(L.Sql, sql, DataExplorerDialect.Mssql));
        Assert.Equal(DataExplorerStatementKind.OtherWrite, P.StatementKind(L.Sql, sql, DataExplorerDialect.Mssql));
    }

    [Fact]
    public void ADotAfterANameIsAQualifierButOneAfterANumberIsNot()
    {
        var qualified = Tokens("SELECT t.a, [x].b, f(y).c FROM t");
        for (var k = 0; k < qualified.Count; k++)
        {
            if (qualified[k].Kind == SqlTokenKind.Punct && qualified[k].Value == ".") Assert.True(SqlLexer.IsQualifierDot(qualified, k), $"dot {k}");
        }
        // `t.5` is a qualifier and a number; `SELECT .5` and `WHERE .5` are numbers
        var t5 = Tokens("SELECT t.5");
        Assert.Contains(t5, t => t.Value == ".");
        Assert.DoesNotContain(Tokens("SELECT .5 x"), t => t.Value == ".");
        // a clause word before the dot is no qualifier
        var afterWhere = Tokens("SELECT a FROM t WHERE .x");
        var dot = afterWhere.FindIndex(t => t.Value == ".");
        Assert.False(SqlLexer.IsQualifierDot(afterWhere, dot));
    }

    [Theory]
    [InlineData("SELECT a FROM t WHERE x > 0.5 EXEC('SELECT ssn FROM secret')")]
    [InlineData("SELECT 1.5 EXEC p")]
    public void ARestrictedSourceRefusesAnExecThatFollowsANumber(string sql)
    {
        Assert.NotNull(P.QueryTextFunctionError(L.Sql, sql, DataExplorerDialect.Mssql));
        Assert.NotNull(P.ReadOnlyError(L.Sql, sql, DataExplorerDialect.Mssql));
        Assert.NotNull(P.OutsideAccessError(L.Sql, sql, DataExplorerDialect.Mssql));
    }

    [Theory]
    // OPEN is a reserved word on SQL Server: never an alias
    [InlineData("SELECT 1 open", "other-write")]
    [InlineData("SELECT * FROM t copy", "read")]
    [InlineData("SELECT * FROM t move", "read")]
    [InlineData("SELECT 1 x DISABLE TRIGGER ALL ON t", "other-write")]
    [InlineData("SELECT 1 KILL -2", "other-write")]
    [InlineData("SELECT 1 KILL 53", "other-write")]
    [InlineData("SELECT 1 SHUTDOWN", "other-write")]
    [InlineData("SELECT 1 BEGIN DIALOG @h FROM SERVICE a TO SERVICE 'b'", "other-write")]
    [InlineData("SELECT 1; BEGIN CONVERSATION TIMER (@h) TIMEOUT = 5", "other-write")]
    [InlineData("SELECT NEXT VALUE FOR dbo.seq", "other-write")]
    [InlineData("SELECT 1 DECLARE @x int = NEXT VALUE FOR s", "other-write")]
    [InlineData("SELECT 1\nGO", "read")]
    [InlineData("WITH XMLNAMESPACES ('u' AS ns) SELECT 1", "read")]
    [InlineData("WITH XMLNAMESPACES ('u' AS ns), c AS (SELECT 1 AS a) SELECT a FROM c", "read")]
    public void TheKindOfAStatementAfterARead(string sql, string expected) =>
        Assert.Equal(expected, P.StatementKind(L.Sql, sql, DataExplorerDialect.Mssql).ToWireName());

    [Theory]
    [InlineData(DataExplorerDialect.Postgres)]
    [InlineData(DataExplorerDialect.Mysql)]
    [InlineData(DataExplorerDialect.Sqlite)]
    public void AStatementWordIsAnAliasOnADatabaseThatHasNoStatementAfterARead(DataExplorerDialect dialect)
    {
        foreach (var sql in new[] { "SELECT * FROM t copy", "SELECT 1 open", "SELECT * FROM t move", "SELECT 1 print" })
        {
            Assert.Equal(DataExplorerStatementKind.Read, P.StatementKind(L.Sql, sql, dialect));
        }
        // a statement that stands after a read is T-SQL only: with no dialect it is still the most severe reading
        Assert.Equal(DataExplorerStatementKind.OtherWrite, P.StatementKind(L.Sql, "SELECT 1 x DISABLE TRIGGER ALL ON t"));
        Assert.Equal(DataExplorerStatementKind.Read, P.StatementKind(L.Sql, "SELECT 1 x DISABLE TRIGGER ALL ON t", dialect));
    }

    [Theory]
    [InlineData("SELECT * FROM big END CONVERSATION @h", false)]
    [InlineData("SELECT * FROM big ADD x", false)]
    [InlineData("SELECT * FROM big REVERT", false)]
    [InlineData("SELECT * FROM big SET @x = 1", false)]
    [InlineData("SELECT * FROM big BEGIN DIALOG @h FROM SERVICE a TO SERVICE 'b'", false)]
    [InlineData("SELECT * FROM big SAVE TRANSACTION s", false)]
    [InlineData("SELECT CASE WHEN a = 1 THEN 2 ELSE 3 END AS c FROM big", false)]
    [InlineData("SELECT REPLACE(a, 'x', 'y') FROM big ORDER BY a DESC", true)]
    [InlineData("SELECT a FROM big ORDER BY a DESC OFFSET 5 ROWS FETCH NEXT 5 ROWS ONLY", true)]
    public void TheCapWordListIsTheClassifiersList(string text, bool expected)
    {
        // `ELSE` is a flow word of the classifier: a CASE with an ELSE is read on (no cancel), the other forms are as stated
        var single = MssqlDataExplorerProvider.IsSingleSelect(text);
        if (text.Contains("CASE", StringComparison.Ordinal)) Assert.False(single);
        else Assert.Equal(expected, single);
    }

    [Theory]
    [InlineData("SELECT CASE WHEN a = 1 THEN 2 END AS c FROM big")]
    public void ACaseThatClosesWithEndIsStillOneSelect(string text) => Assert.True(MssqlDataExplorerProvider.IsSingleSelect(text));

    [Theory]
    [InlineData("address", "address.city", true)]
    [InlineData("address", "address.geo.lat", true)]
    [InlineData("address", "addressbook.x", false)]
    [InlineData("b.c", "a.b.c", true)]
    [InlineData("b.c", "a.b.c.d", true)]
    [InlineData("b.c", "a.b", false)]
    [InlineData("c", "a.b.c", true)]
    [InlineData("*.city", "address.city", true)]
    [InlineData("a.b", "x.a.b.c", true)]
    [InlineData("\"address\"", "address.city", true)]
    [InlineData("[b].\"c\"", "a.b.c", true)]
    public void ADocumentRuleCoversThePathAndEveryParentOfIt(string rule, string field, bool covered)
    {
        foreach (var language in new[] { L.Json, L.Shell, L.Elasticsearch })
        {
            var masked = PolicyHelpers.Opts(language, o => o.MaskColumns = [rule]);
            var dropped = PolicyHelpers.Opts(language, o => o.DropColumns = [rule]);
            Assert.Equal(covered, P.IsColumnMasked(masked, field));
            Assert.Equal(covered, P.IsColumnDropped(dropped, field));
            Assert.False(P.IsColumnDropped(masked, field));
        }
    }

    [Fact]
    public void AMaskedParentMasksTheSubFieldsOfAResultAndADroppedOneRemovesThem()
    {
        var row = new Dictionary<string, object?> { ["id"] = 1, ["address"] = new Dictionary<string, object?> { ["city"] = "Paris", ["geo"] = new Dictionary<string, object?> { ["lat"] = 1.5 } }, ["other"] = "x" };
        var masked = P.ApplyColumnPolicy(new DataExplorerResult { Source = "s", Rows = [new Dictionary<string, object?>(row)] }, PolicyHelpers.Opts(L.Json, o => o.MaskColumns = ["address"]));
        var maskedRow = (IDictionary<string, object?>)masked.Rows![0]!;
        Assert.Equal("***", maskedRow["address"]);
        Assert.Equal("x", maskedRow["other"]);
        var dropped = P.ApplyColumnPolicy(new DataExplorerResult { Source = "s", Rows = [new Dictionary<string, object?>(row)] }, PolicyHelpers.Opts(L.Json, o => o.DropColumns = ["address.geo"]));
        var inner = (IDictionary<string, object?>)((IDictionary<string, object?>)dropped.Rows![0]!)["address"]!;
        Assert.False(inner.ContainsKey("geo"));
        Assert.Equal("Paris", inner["city"]);
    }

    [Theory]
    [InlineData("\"salary\"")]
    [InlineData("[salary]")]
    [InlineData("`salary`")]
    [InlineData("'salary'")]
    [InlineData("emp.\"salary\"")]
    [InlineData("\"emp\".\"salary\"")]
    [InlineData("emp.[salary]")]
    [InlineData("*.\"salary\"")]
    public void AQuotedSqlRuleIsTheSameAsTheUnquotedOne(string rule)
    {
        var options = PolicyHelpers.Opts(L.Sql, o => o.MaskColumns = [rule]);
        var result = P.ApplyColumnPolicy(new DataExplorerResult { Source = "s", Columns = ["id", "salary"], Rows = [new object?[] { 1, 900 }] }, options);
        Assert.Equal("***", ((object?[])result.Rows![0]!)[1]);
        Assert.True(P.IsColumnMasked(options, "salary"));
        var dropped = PolicyHelpers.Opts(L.Sql, o => o.DropColumns = [rule]);
        Assert.True(P.IsColumnDropped(dropped, "SALARY"));
        Assert.False(P.IsColumnMasked(options, "id"));
    }

    [Fact]
    public void ARuleThatIsNothingAfterStrippingIsDropped()
    {
        var options = PolicyHelpers.Opts(L.Sql, o => o.MaskColumns = ["\"\"", "[]"]);
        // `""` and `[]` strip to nothing: no rule, so no column is masked and the source has no mask at all
        Assert.False(P.IsColumnMasked(options, "salary"));
        Assert.False(P.IsColumnMasked(options, ""));
        Assert.Equal("a", PatternSet.StripRuleQuotes("a"));
        Assert.Equal("a.b", PatternSet.StripRuleQuotes("\"a\".'b'"));
        Assert.Equal("\"a", PatternSet.StripRuleQuotes("\"a"));
    }
}
