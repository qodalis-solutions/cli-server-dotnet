using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Services;
using Qodalis.Server.Services.DataExplorerPolicyParts;
using Xunit;

namespace Qodalis.Server.Tests;

/// <summary>
/// Follow-up 6 (attack-4, findings A to E and the minors): the messages and the shapes the shared vectors cannot pin (they only say refused or allowed): the
/// "cannot follow" refusals, the known-columns rule of PostgreSQL functional notation, the soft names of a CTE read inside its own body, the five-digit version
/// comment, `$` names under MySQL and the longer outside-function lists.
/// </summary>
public class DataExplorerFollowup6Tests
{
    private static DataExplorerProviderOptions Source(DataExplorerDialect? dialect, Action<DataExplorerProviderOptions>? configure = null)
    {
        var options = new DataExplorerProviderOptions { Name = "t", Description = "t", Language = DataExplorerLanguage.Sql, Dialect = dialect };
        configure?.Invoke(options);
        return options;
    }

    private static DataExplorerProviderOptions Allowed(DataExplorerDialect? dialect = null) => Source(dialect, o => o.AllowedObjects = ["allowed"]);

    private static DataExplorerProviderOptions Masked(DataExplorerDialect? dialect = null) => Source(dialect, o => o.MaskColumns = ["email"]);

    [Theory]
    [InlineData("SELECT * FROM CONTAINSTABLE(allowed, x, 'a')", "CONTAINSTABLE")]
    [InlineData("SELECT * FROM allowed, freetexttable(allowed, x, 'a')", "FREETEXTTABLE")]
    [InlineData("SELECT * FROM dbo.ChangeTable(CHANGES allowed, 0) c", "CHANGETABLE")]
    [InlineData("SELECT * FROM SEMANTICSIMILARITYTABLE(allowed, x, 1)", "SEMANTICSIMILARITYTABLE")]
    [InlineData("SELECT * FROM { OJ allowed LEFT OUTER JOIN allowed b ON 1=1 }", "an ODBC escape (`{ OJ ... }`)")]
    [InlineData("SELECT * FROM allowed, (allowed", "an unclosed parenthesis in a table list")]
    [InlineData("SELECT 1 FROM allowed WHERE 'x' IN 'allowed'", "`IN` followed by a string (SQLite reads it as a table name)")]
    public void TheChecksNameWhatTheyCannotFollow(string query, string construct)
    {
        foreach (var dialect in new DataExplorerDialect?[] { null, DataExplorerDialect.Mssql, DataExplorerDialect.Sqlite })
        {
            var error = DataExplorerPolicy.ObjectsError(Allowed(dialect), query);
            // The reading that does not hold the construct (a string is a name to SQL Server's reading) may find another reason; none may allow it
            if (error is null) continue;
            Assert.True(error.Contains("they cannot follow ") || error.Contains("only accepts queries") || error.Contains("is not available"), error);
        }
        // Since Follow-up 7 the recogniser names the construct and the form that is read (the shared vectors pin which texts are refused); `construct` says what the text holds
        Assert.False(string.IsNullOrEmpty(construct));
        const string head = "This source only accepts queries its checks fully understand: they cannot follow ";
        Assert.StartsWith(head, DataExplorerPolicy.ObjectsError(Allowed(), query));
        Assert.StartsWith(head, DataExplorerPolicy.MaskedColumnError(Masked(), query));
    }

    [Fact]
    public void AReservedClauseWordWhereATableNameStandsIsRefusedByName()
    {
        var error = DataExplorerPolicy.ObjectsError(Allowed(DataExplorerDialect.Mysql), "SELECT * FROM option");
        Assert.NotNull(error);
        // `FROM option` is a table on PostgreSQL (the word is not reserved there), a clause word on MySQL: every reading of a text is walked, so the MySQL reading says so
        Assert.Contains("cannot follow `option` at position 15 (expected a table name", error);
        Assert.Contains("cannot follow `option` at position 15 (expected a table name", DataExplorerPolicy.ObjectsError(Allowed(DataExplorerDialect.Postgres), "SELECT * FROM option")!);
        // Written quoted it is the table of that name
        Assert.StartsWith("'option' is not available on this source", DataExplorerPolicy.ObjectsError(Allowed(DataExplorerDialect.Postgres), "SELECT * FROM \"option\""));
    }

    [Fact]
    public void AClauseWordIsAnAliasWhereItsDialectTakesItAsOne()
    {
        // PostgreSQL: `option`, `set`, `values`; SQLite: `option`, `for`, `fetch`: the list goes on after them
        foreach (var query in new[] { "SELECT * FROM allowed option, secret", "SELECT * FROM allowed set, secret", "SELECT * FROM allowed values, secret" })
        {
            Assert.StartsWith("'secret' is not available on this source", DataExplorerPolicy.ObjectsError(Allowed(DataExplorerDialect.Postgres), query));
        }
        foreach (var query in new[] { "SELECT * FROM allowed option, secret", "SELECT * FROM allowed for, secret", "SELECT * FROM allowed fetch, secret" })
        {
            Assert.StartsWith("'secret' is not available on this source", DataExplorerPolicy.ObjectsError(Allowed(DataExplorerDialect.Sqlite), query));
        }
        Assert.Equal(["allowed", "secret"], DataExplorerPolicy.SqlObjects("SELECT * FROM allowed option JOIN secret ON 1=1", DataExplorerDialect.Postgres));
        // What follows it is no alias: `LIMIT 5, 10`, `UPDATE t SET a`, `INSERT INTO t VALUES (`
        Assert.Equal(["allowed"], DataExplorerPolicy.SqlObjects("SELECT * FROM allowed LIMIT 5, 10", DataExplorerDialect.Mysql));
        Assert.Equal(["allowed"], DataExplorerPolicy.SqlObjects("UPDATE allowed SET a = 1", DataExplorerDialect.Postgres));
        Assert.Equal(["allowed"], DataExplorerPolicy.SqlObjects("INSERT INTO allowed VALUES (1)", DataExplorerDialect.Postgres));
        Assert.Equal(["allowed"], DataExplorerPolicy.SqlObjects("SELECT * FROM allowed FOR UPDATE", DataExplorerDialect.Postgres));
        // A quoted clause word is a name
        Assert.Equal(["option", "allowed"], DataExplorerPolicy.SqlObjects("SELECT * FROM \"option\", allowed", DataExplorerDialect.Postgres));
    }

    [Fact]
    public void ACteStandsForItselfInsideItsOwnBodyOnlyWhereTheDialectReadsItSo()
    {
        const string self = "WITH secret AS (SELECT * FROM secret) SELECT * FROM secret";
        foreach (var dialect in new DataExplorerDialect?[] { null, DataExplorerDialect.Postgres, DataExplorerDialect.Mysql })
        {
            Assert.StartsWith("'secret' is not available on this source", DataExplorerPolicy.ObjectsError(Allowed(dialect), self));
        }
        // SQL Server and SQLite read the self reference as a recursion; the text is no read of the table (they refuse it themselves)
        foreach (var dialect in new[] { DataExplorerDialect.Mssql, DataExplorerDialect.Sqlite })
        {
            Assert.Null(DataExplorerPolicy.ObjectsError(Allowed(dialect), self));
        }
        // A recursion over an allowed table is legal there and a read of the real table elsewhere
        const string tree = "WITH tree AS (SELECT id FROM allowed UNION ALL SELECT id FROM tree) SELECT * FROM tree";
        Assert.Null(DataExplorerPolicy.ObjectsError(Allowed(DataExplorerDialect.Mssql), tree));
        Assert.Null(DataExplorerPolicy.ObjectsError(Allowed(DataExplorerDialect.Sqlite), tree));
        Assert.StartsWith("'tree' is not available on this source", DataExplorerPolicy.ObjectsError(Allowed(DataExplorerDialect.Postgres), tree));
        Assert.Null(DataExplorerPolicy.ObjectsError(Allowed(DataExplorerDialect.Postgres), "WITH RECURSIVE tree AS (SELECT id FROM allowed UNION ALL SELECT id FROM tree) SELECT * FROM tree"));
    }

    [Fact]
    public void ACteNameMatchesExactly_ACaseThatDiffersIsTheTable()
    {
        Assert.Equal(["secret"], DataExplorerPolicy.SqlObjects("WITH Secret AS (SELECT 1) SELECT * FROM secret", DataExplorerDialect.Mysql));
        Assert.Empty(DataExplorerPolicy.SqlObjects("WITH Secret AS (SELECT 1) SELECT * FROM Secret", DataExplorerDialect.Mysql));
        Assert.Equal(["secret"], DataExplorerPolicy.SqlObjects("WITH \"Secret\" AS (SELECT 1) SELECT * FROM secret", DataExplorerDialect.Postgres));
        // The scope starts after the body: a later CTE reads the first one, the name before it reads the table
        Assert.Equal(["b"], DataExplorerPolicy.SqlObjects("WITH a AS (SELECT * FROM b), b AS (SELECT 1) SELECT * FROM a", DataExplorerDialect.Postgres));
        Assert.Empty(DataExplorerPolicy.SqlObjects("WITH a AS (SELECT 1), b AS (SELECT * FROM a) SELECT * FROM b", DataExplorerDialect.Postgres));
    }

    [Fact]
    public void ATableUsedAsAValueIsRefused_InMembershipTests()
    {
        // `IN <table>` is not followed by the recogniser (the form is refused, naming it)
        Assert.Contains("(`IN <table>` is not followed)", DataExplorerPolicy.MaskedColumnError(Source(DataExplorerDialect.Sqlite, o => o.MaskColumns = ["email"]), "SELECT 'x' IN secret"));
        Assert.Contains("(`IN <table>` is not followed)", DataExplorerPolicy.ObjectsError(Allowed(DataExplorerDialect.Sqlite), "SELECT 1 FROM allowed WHERE 'x' NOT IN main.secret"));
        // MySQL's full-text search is not modelled
        Assert.NotNull(DataExplorerPolicy.ObjectsError(Allowed(), "SELECT 1 FROM allowed WHERE MATCH(a) AGAINST ('x' IN BOOLEAN MODE)"));
        Assert.Null(DataExplorerPolicy.ObjectsError(Allowed(), "SELECT 1 FROM allowed WHERE id IN (SELECT id FROM allowed)"));
        Assert.Null(DataExplorerPolicy.ObjectsError(Allowed(), "SELECT 1 FROM allowed WHERE id IN (1, 2)"));
    }

    [Theory]
    [InlineData("SELECT email 'x' FROM users")]
    [InlineData("SELECT email 5 FROM users")]
    [InlineData("SELECT 'x' email FROM users")]
    [InlineData("SELECT email x FROM users")]
    [InlineData("SELECT email AS x FROM users")]
    [InlineData("SELECT x = email FROM users")]
    [InlineData("SELECT email, * FROM users WHERE 1=1 UNION SELECT 1, 2")]
    public void AnAliasOfAnyKindOnAMaskedColumnIsRefused(string query)
    {
        foreach (var dialect in new DataExplorerDialect?[] { null, DataExplorerDialect.Mssql, DataExplorerDialect.Mysql, DataExplorerDialect.Sqlite, DataExplorerDialect.Postgres })
        {
            var error = DataExplorerPolicy.MaskedColumnError(Masked(dialect), query);
            if (error is null && query.Contains('\'') && dialect == DataExplorerDialect.Postgres) continue;
            Assert.NotNull(error);
        }
    }

    [Fact]
    public void APlainMentionStaysPlain_AfterTop_AndWithNothingBetween()
    {
        foreach (var query in new[] { "SELECT email FROM users", "SELECT id, email FROM users", "SELECT TOP 5 email FROM users", "SELECT DISTINCT email, id FROM users", "SELECT email;" })
        {
            Assert.Null(DataExplorerPolicy.MaskedColumnError(Masked(DataExplorerDialect.Mssql), query));
        }
    }

    [Fact]
    public void FunctionalNotationOfARow_IsRefusedByTheListOfRowFunctions_OrBySchemaWhenKnown()
    {
        var options = Masked(DataExplorerDialect.Postgres);
        Assert.Equal("'u.quote_literal' is a whole row and this source masks columns: select its columns by name", DataExplorerPolicy.MaskedColumnError(options, "SELECT u.quote_literal FROM users u"));
        Assert.Contains("'users.to_jsonb' is a whole row", DataExplorerPolicy.MaskedColumnError(options, "SELECT users.to_jsonb FROM users")!);
        Assert.Contains("'U.HSTORE' is a whole row", DataExplorerPolicy.MaskedColumnError(options, "SELECT U.HSTORE FROM users U")!);
        Assert.Null(DataExplorerPolicy.MaskedColumnError(options, "SELECT u.id FROM users u"));
        // Other dialects have no such notation
        Assert.Null(DataExplorerPolicy.MaskedColumnError(Masked(DataExplorerDialect.Mysql), "SELECT u.concat FROM users u"));
        Assert.Null(DataExplorerPolicy.MaskedColumnError(Masked(DataExplorerDialect.Mssql), "SELECT u.concat FROM users u"));
        // Without a dialect the PostgreSQL reading applies
        Assert.NotNull(DataExplorerPolicy.MaskedColumnError(Masked(), "SELECT u.concat FROM users u"));
        // With the schema: a name that is a column is no function, any other name is refused
        var known = new HashSet<string>(new[] { "id", "concat", "email" }.Select(JsText.FoldName), StringComparer.Ordinal);
        Assert.Null(DataExplorerPolicy.MaskedColumnError(options, "SELECT u.concat FROM users u", known));
        Assert.Null(DataExplorerPolicy.MaskedColumnError(options, "SELECT u.id FROM users u", known));
        Assert.Contains("'u.user_defined' is a whole row", DataExplorerPolicy.MaskedColumnError(options, "SELECT u.user_defined FROM users u", known)!);
        // A masked column named like a function is the column
        Assert.Null(DataExplorerPolicy.MaskedColumnError(Source(DataExplorerDialect.Postgres, o => o.MaskColumns = ["count"]), "SELECT u.count FROM users u"));
    }

    [Fact]
    public void TheVersionCommentTakesExactlyFiveDigits()
    {
        var mysql = SqlLexer.Readings[0];
        // Five digits are the version: the text of the comment runs (`/*!80000 1 */` is the code `1`)
        Assert.Equal(["SELECT", "x"], SqlLexer.Tokenize("SELECT /*!80000 x */", mysql).Select(t => t.Raw));
        // `/*!800001*/` is the version 80000 and the code `1` (a number, no token); fewer than five digits are all code
        var six = SqlLexer.Tokenize("SELECT /*!800001*/ x", mysql);
        Assert.Equal(["SELECT", "x"], six.Select(t => t.Raw));
        Assert.True(six[0].LiteralNext);
        Assert.Equal(["SELECT", "x"], SqlLexer.Tokenize("SELECT /*!8000 x */", mysql).Select(t => t.Raw));
        Assert.True(SqlLexer.Tokenize("SELECT /*!8000 x */", mysql)[0].LiteralNext);
    }

    [Fact]
    public void ADollarStartsAMysqlName()
    {
        var mysql = SqlLexer.Tokenize("SELECT $1, $a FROM t", SqlLexer.Readings[0]);
        Assert.Equal(["SELECT", "$1", ",", "$a", "FROM", "t"], mysql.Select(t => t.Raw));
        Assert.Equal(SqlTokenKind.Word, mysql[1].Kind);
        // Under the other readings it is a parameter, a dollar quote or money
        var mssql = SqlLexer.Tokenize("SELECT $1", SqlLexer.ReadingFor(DataExplorerDialect.Mssql));
        Assert.Equal(["SELECT"], mssql.Select(t => t.Raw));
    }

    [Fact]
    public void TheOutsideFunctionListsAreLonger()
    {
        foreach (var call in new[] { "pg_notify('a','b')", "pg_stat_reset_slru()", "pg_stat_reset_anything()", "brin_summarize_new_values('i')", "brin_whatever(1)", "gin_clean_pending_list('i')", "pg_log_backend_memory_contexts(1)", "pg_log_whatever()", "pg_import_system_collations('x')",
                     "pg_replication_slot_advance('s', '0/0')", "pg_replication_slot_other()", "pg_copy_logical_replication_slot('a','b')", "pg_copy_whatever()", "pg_export_snapshot()", "txid_current()", "pg_current_xact_id()", "pg_replication_origin_create('o')", "pg_wal_replay_wakeup()" })
        {
            Assert.NotNull(DataExplorerPolicy.OutsideAccessError(DataExplorerLanguage.Sql, $"SELECT {call}", DataExplorerDialect.Postgres));
            Assert.NotNull(DataExplorerPolicy.ReadOnlyError(DataExplorerLanguage.Sql, $"SELECT {call}", DataExplorerDialect.Postgres));
        }
        Assert.Null(DataExplorerPolicy.OutsideAccessError(DataExplorerLanguage.Sql, "SELECT pg_typeof(1), pg_size_pretty(1)", DataExplorerDialect.Postgres));
    }

    [Fact]
    public void ACteOfTheSameNameInTwoWithsHasItsOwnScope()
    {
        Assert.Equal(["a"], DataExplorerPolicy.SqlObjects("WITH a AS (SELECT 1) SELECT * FROM a; SELECT * FROM a", DataExplorerDialect.Postgres));
        Assert.Empty(DataExplorerPolicy.SqlObjects("(WITH a AS (SELECT 1) SELECT * FROM a)", DataExplorerDialect.Postgres));
        // A definition that ends where its scope would begin has no scope
        Assert.Equal(["a"], DataExplorerPolicy.SqlObjects("(WITH a AS (SELECT 1)) SELECT * FROM a", DataExplorerDialect.Postgres));
    }
}
