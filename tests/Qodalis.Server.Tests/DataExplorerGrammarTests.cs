using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Services;
using Qodalis.Server.Services.DataExplorerPolicyParts;

namespace Qodalis.Server.Tests;

/// <summary>
/// The recogniser of restricted SQL sources (Follow-up 7 and 8; the port of Node's <c>data-explorer-grammar.test.ts</c>). The accepted and refused texts per dialect are the
/// shared <c>policyRegressions</c> vectors; this pins what a vector cannot: the facts the parser keeps, the messages, the nesting limit and the name matching.
/// </summary>
public class DataExplorerGrammarTests
{
    private static DataExplorerProviderOptions Options(DataExplorerDialect? dialect, Action<DataExplorerProviderOptions>? extra = null)
    {
        var o = new DataExplorerProviderOptions { Name = "t", Description = "t", Language = DataExplorerLanguage.Sql, Dialect = dialect, AllowedObjects = ["users", "allowed"], MaskColumns = ["email"], DropColumns = ["ssn"] };
        extra?.Invoke(o);
        return o;
    }

    private static string? Refusal(DataExplorerDialect? dialect, string text, Action<DataExplorerProviderOptions>? extra = null) =>
        DataExplorerStatementChecks.Refusal(Options(dialect, extra), text, readOnly: true)?.Error;

    private static GrammarResult Parse(DataExplorerDialect dialect, string text) =>
        SqlGrammar.Recognise(SqlLexer.Tokenize(text, SqlLexer.ReadingFor(dialect), true, true), SqlRestricted.GrammarDialectOf(SqlLexer.ReadingFor(dialect)));

    [Fact]
    public void CollectsEveryObjectAtEveryDepthInEveryClause()
    {
        var r = Parse(DataExplorerDialect.Postgres, "SELECT (SELECT 1 FROM a) FROM b JOIN c ON c.x IN (SELECT 1 FROM d) WHERE EXISTS (SELECT 1 FROM e) ORDER BY (SELECT 1 FROM f) LIMIT (SELECT 1 FROM g)");
        Assert.True(r.Ok);
        Assert.Equal(["a", "b", "c", "d", "e", "f", "g"], r.Recognition!.Objects.Select(o => string.Join(".", o.Parts.Select(p => p.Text))));
    }

    [Fact]
    public void MarksAPlainItemOfTheOutermostSelectAndNothingElse()
    {
        var r = Parse(DataExplorerDialect.Postgres, "SELECT email, upper(email), email AS e FROM users WHERE email = 1");
        Assert.True(r.Ok);
        Assert.Equal([true, false, false, false], r.Recognition!.Mentions.Where(m => m.Name == "email").Select(m => m.Plain));
        var set = Parse(DataExplorerDialect.Postgres, "SELECT email FROM users UNION SELECT email FROM users");
        Assert.True(set.Recognition!.Mentions.All(m => !m.Plain));
    }

    [Fact]
    public void ANumberExpressionInOrderByIsAPositionOfUnknownValue()
    {
        var r = Parse(DataExplorerDialect.Sqlite, "SELECT id, email FROM users ORDER BY +2, (2), 2 COLLATE NOCASE, 1 + 1, 1");
        Assert.True(r.Ok);
        Assert.Equal([2d, 2d, 2d, null, 1d], r.Recognition!.Positionals.Select(p => p.N));
    }

    [Fact]
    public void NamesTheConstructAndItsPosition()
    {
        var message = Refusal(DataExplorerDialect.Postgres, "SELECT * FROM generate_series(1, 3) g");
        Assert.Contains("cannot follow `generate_series`", message);
        Assert.Contains("at position 15", message);
        Assert.Contains("expected a table name", message);
        Assert.Matches("cannot follow `SELECT` at position 21 after the end of the statement", Refusal(DataExplorerDialect.Mssql, "SELECT 1 FROM users SELECT 2 FROM users")!);
    }

    [Fact]
    public void SaysWhatToChangeForAMaskedColumnAWholeRowAndAHiddenObject()
    {
        Assert.Matches("Masked column 'email' can only be selected by its own name: it is in WHERE", Refusal(DataExplorerDialect.Postgres, "SELECT id FROM users WHERE email = 'a'")!);
        Assert.Matches("inside an expression or with an alias", Refusal(DataExplorerDialect.Postgres, "SELECT email AS e FROM users")!);
        Assert.Matches("'u' is a whole row", Refusal(DataExplorerDialect.Postgres, "SELECT u FROM users u")!);
        Assert.Matches("it is used as the name of an alias, table alias or CTE", Refusal(DataExplorerDialect.Postgres, "SELECT 1 FROM allowed email")!);
        Assert.Equal("'secret' is not available on this source", Refusal(DataExplorerDialect.Mssql, "SELECT 1 FROM secret"));
        Assert.Contains("names match as the database reads them: an unquoted name is folded to lower case, a quoted one is exact", Refusal(DataExplorerDialect.Postgres, "SELECT 1 FROM \"Users\"")!);
    }

    [Fact]
    public void ExplainIsNoQueryText_AndNonAsciiNamesAreRefused()
    {
        Assert.Contains("use the explain operation for a plan", Refusal(DataExplorerDialect.Postgres, "EXPLAIN SELECT id FROM users")!);
        Assert.StartsWith("Names with non-ASCII characters cannot be checked on a restricted source", Refusal(DataExplorerDialect.Mssql, "SELECT café FROM allowed")!);
        // A rule that spells the name accepts exactly that name
        Assert.Null(Refusal(DataExplorerDialect.Mssql, "SELECT café FROM allowed", o => o.MaskColumns = ["café"]));
        Assert.Contains("is longer than the database keeps (63 bytes (PostgreSQL))", Refusal(DataExplorerDialect.Postgres, $"SELECT {new string('a', 64)} FROM allowed")!);
    }

    [Fact]
    public void AtIsAParameterOnlyWhenTheRequestHoldsItsName()
    {
        var options = Options(DataExplorerDialect.Postgres);
        Assert.NotNull(DataExplorerPolicy.MaskedColumnError(options, "SELECT id FROM users WHERE @email = 1"));
        Assert.Null(DataExplorerPolicy.MaskedColumnError(options, "SELECT id FROM users WHERE @email = 1", null, new HashSet<string> { "email" }));
    }

    [Fact]
    public void NestingIsBoundedAndNeverThrows()
    {
        static string Nest(int n) => $"SELECT {new string('(', n)}1{new string(')', n)} FROM allowed";
        Assert.Null(Refusal(DataExplorerDialect.Postgres, Nest(30)));
        Assert.Matches($"more than {SqlGrammar.MaxDepth} levels deep", Refusal(DataExplorerDialect.Postgres, Nest(70))!);
        Assert.Matches("levels deep", Refusal(DataExplorerDialect.Postgres, Nest(40_000))!);
        Assert.Matches($"more than {SqlGrammar.MaxDepth} levels deep", Refusal(DataExplorerDialect.Mssql, "SELECT " + string.Concat(Enumerable.Repeat("1 AT TIME ZONE (", 70)) + "'UTC'" + new string(')', 70) + " FROM allowed")!);
        // A chain of unary operators or casts is a loop, not a recursion
        Assert.Null(Refusal(DataExplorerDialect.Postgres, $"SELECT {string.Concat(Enumerable.Repeat("- ", 20_000))}1 FROM allowed"));
        Assert.Null(Refusal(DataExplorerDialect.Postgres, $"SELECT id{string.Concat(Enumerable.Repeat("::int", 10_000))} FROM allowed"));
    }

    [Fact]
    public void NamesMatchAsTheEngineResolvesThem()
    {
        static Patterns.SqlNamePart Q(string t) => new(t, true);
        static Patterns.SqlNamePart U(string t) => new(t, false);
        Assert.True(Patterns.IsSqlNameAllowed([U("USERS")], ["users"], SqlGrammarDialect.Postgres));
        Assert.False(Patterns.IsSqlNameAllowed([Q("Users")], ["users"], SqlGrammarDialect.Postgres));
        Assert.False(Patterns.IsSqlNameAllowed([U("Users")], ["users"], SqlGrammarDialect.Mysql));
        Assert.True(Patterns.IsSqlNameAllowed([Q("users  ")], ["users"], SqlGrammarDialect.Mssql));
        Assert.False(Patterns.IsSqlNameAllowed([Q("users  ")], ["users"], SqlGrammarDialect.Sqlite));
        Assert.False(Patterns.IsSqlNameAllowed([U("sales"), U("dbo"), U("secret")], ["sales.*"], SqlGrammarDialect.Mssql));
        // A wildcard never allows a system catalog; an exact entry does
        Assert.False(Patterns.IsSqlNameAllowed([U("information_schema"), U("columns")], ["*"], SqlGrammarDialect.Postgres));
        Assert.True(Patterns.IsSqlNameAllowed([U("information_schema"), U("columns")], ["information_schema.columns"], SqlGrammarDialect.Postgres));
    }

    [Fact]
    public void ASourceWithoutADialectMustPassEveryReading()
    {
        Assert.NotNull(Refusal(null, "SELECT TOP 5 id FROM allowed"));
        Assert.NotNull(Refusal(null, "SELECT id FROM allowed LIMIT 5"));
        Assert.Null(Refusal(null, "SELECT id FROM allowed"));
    }
}
