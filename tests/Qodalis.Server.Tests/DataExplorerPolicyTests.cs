using System.Diagnostics;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Services;
using Xunit.Abstractions;
using L = Qodalis.Server.Abstractions.DataExplorer.DataExplorerLanguage;
using P = Qodalis.Server.Services.DataExplorerPolicy;

namespace Qodalis.Server.Tests;

// The data explorer policy as the workbench needs it (ported from the Node server's policy tests, spec: web-cli
// docs/superpowers/specs/2026-12-26-data-explorer-workbench-design.md): messages, the exported lists, hostile input timing,
// result masking by path and the dialect. The decisions themselves are the shared vectors (DataExplorerVectorTests).

/// <summary>
/// The tests that bound their running time. They run one after the other and not beside the other test classes: under a
/// full parallel run a machine that is busy with other work makes a bound of a second unreliable.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class DataExplorerTimingCollection
{
    /// <summary>The collection's name.</summary>
    public const string Name = "DataExplorerTiming";
}

/// <summary>
/// Whether the tests that assert on wall-clock growth run. They run by default, so a developer sees a slowdown at once. On a shared CI
/// runner (two virtual CPUs, other jobs beside it) a ratio of two timings is not reliable, so they are skipped when the environment
/// variable <c>CI</c> is set, unless <c>DX_TIMING=1</c>. The hang guards stay: the inputs still run to completion, with a generous bound.
/// </summary>
internal static class TimingGate
{
    private static bool IsSet(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v && v is not ("0" or "false" or "False");

    /// <summary>Why the timing tests are skipped, or null when they run.</summary>
    internal static readonly string? SkipReason = IsSet("CI") && !IsSet("DX_TIMING")
        ? "wall-clock growth is not asserted on a shared CI runner (set DX_TIMING=1 to run it); the completion tests still run"
        : null;

    /// <summary>The hang guard: a check that takes this long is stuck, however slow the machine is (generous on CI).</summary>
    internal static double HangGuardMs => SkipReason is null ? 10_000 : 60_000;
}

/// <summary>A <c>[Fact]</c> that asserts on wall-clock time: skipped on CI (see <see cref="TimingGate"/>).</summary>
internal sealed class TimingFactAttribute : FactAttribute
{
    public TimingFactAttribute() { Skip = TimingGate.SkipReason; }
}

/// <summary>A <c>[Theory]</c> that asserts on wall-clock time: skipped on CI (see <see cref="TimingGate"/>).</summary>
internal sealed class TimingTheoryAttribute : TheoryAttribute
{
    public TimingTheoryAttribute() { Skip = TimingGate.SkipReason; }
}

internal static class PolicyHelpers
{
    internal const int N = 100_000;

    internal static DataExplorerProviderOptions Opts(DataExplorerLanguage language = L.Sql, Action<DataExplorerProviderOptions>? configure = null) =>
        DataExplorerVectors.Options(language, null, configure);

    /// <summary>The milliseconds a call takes.</summary>
    internal static double Time(Action action)
    {
        var watch = Stopwatch.StartNew();
        action();
        return watch.Elapsed.TotalMilliseconds;
    }

    /// <summary>
    /// Calls that settle the JIT (tiered compilation, on-stack replacement) and the allocator before anything is measured: at least 2,
    /// then up to 20 or until 150 ms have passed, so a call that takes a second is not repeated 20 times.
    /// </summary>
    internal static void WarmUp(Action call)
    {
        var watch = Stopwatch.StartNew();
        for (var i = 0; i < 20 && (i < 2 || watch.ElapsedMilliseconds < 150); i++) call();
    }

    /// <summary>
    /// The minimum of several runs after a warm-up, in milliseconds (a run that a busy machine interrupts does not decide): at least
    /// <paramref name="minRuns"/> runs, then it stops as soon as two successive minima agree within 10%, at most 25 runs.
    /// </summary>
    internal static double Minimum(Action call, int minRuns)
    {
        WarmUp(call);
        var best = double.MaxValue;
        for (var run = 1; run <= 25; run++)
        {
            var previous = best;
            best = Math.Min(best, Time(call));
            if (run >= minRuns && previous <= best * 1.1) break;
        }
        return best;
    }

    /// <summary>
    /// Linearity: the time at the whole size against the time at a quarter of it, each the minimum of several runs after a warm-up (at
    /// least 5 for the small size, 3 for the large). A linear check takes about four times as long, a quadratic one sixteen; the bound is
    /// 9. A time under 50 ms is too short to tell from the machine (a run of a few milliseconds is mostly the JIT, the allocator and the
    /// timer, and a text this long allocates large arrays whose collections add a step to the cost between 25k and 100k characters), so
    /// the small size counts as 50 ms at least: a check that takes under 450 ms at the whole size passes, as it does under the floor. A
    /// failed comparison is measured once more before it counts, so a burst of load that stretched one run does not decide. Returns the
    /// last measurement.
    /// </summary>
    internal static (bool Linear, double Quarter, double Whole) CheckLinear(Func<int, Action> at, int whole)
    {
        const double ratio = 9;
        const double floorMs = 50;
        (bool, double, double) last = default;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var quarter = Minimum(at(whole / 4), 5);
            var all = Minimum(at(whole), 3);
            last = (all <= floorMs || all <= ratio * Math.Max(quarter, floorMs), quarter, all);
            if (last.Item1) break;
        }
        return last;
    }

    /// <summary><paramref name="unit"/> repeated and cut to exactly <paramref name="length"/> characters.</summary>
    internal static string Repeat(string unit, int length = N)
    {
        var sb = new System.Text.StringBuilder(length + unit.Length);
        while (sb.Length < length) sb.Append(unit);
        return sb.ToString(0, length);
    }

    internal static readonly DataExplorerDialect?[] Dialects = [DataExplorerDialect.Postgres, DataExplorerDialect.Mssql, DataExplorerDialect.Mysql, DataExplorerDialect.Sqlite, null];
}

public class DataExplorerPolicyMessageTests
{
    private static DataExplorerProviderOptions Opts(DataExplorerLanguage language = L.Sql, Action<DataExplorerProviderOptions>? configure = null) => PolicyHelpers.Opts(language, configure);

    [Fact]
    public void OutsideAccessError_NamesTheFunctionTheStatementWordOrTheSyntax()
    {
        Assert.Equal("Read-only source: function dblink_exec is not allowed", P.OutsideAccessError(L.Sql, "SELECT dblink_exec('x', 'y')"));
        Assert.Equal("Read-only source: function pg_sleep is not allowed", P.OutsideAccessError(L.Sql, "SELECT pg_sleep(5)"));
        Assert.Equal("Read-only source: SHUTDOWN is not allowed", P.OutsideAccessError(L.Sql, "SELECT 1 SHUTDOWN"));
        Assert.Equal("Read-only source: EXEC is not allowed", P.OutsideAccessError(L.Sql, "SELECT 1 EXEC xp_cmdshell 'dir'"));
        Assert.Equal("Read-only source: xp_cmdshell is not allowed", P.OutsideAccessError(L.Sql, "SELECT xp_cmdshell('dir')"));
        Assert.Equal("Read-only source: sp_oacreate is not allowed", P.OutsideAccessError(L.Sql, "SELECT sys_exec FROM t WHERE sp_oacreate = 1"));
        Assert.Equal("Read-only source: INTO OUTFILE is not allowed", P.OutsideAccessError(L.Sql, "SELECT * INTO OUTFILE '/tmp/x' FROM t"));
        Assert.Equal("Read-only source: end lines with \\n or \\r\\n", P.OutsideAccessError(L.Sql, "SELECT 1\r-- x\rSELECT 2"));
        Assert.Contains("Unicode", P.OutsideAccessError(L.Sql, "SELECT U&\"pg\\005fsleep\"(1)"));
    }

    [Fact]
    public void OutsideAccessError_DoesNotJudgeTheStatementStructure()
    {
        Assert.Null(P.OutsideAccessError(L.Sql, "DELETE FROM t"));
        Assert.Null(P.OutsideAccessError(L.Sql, "SELECT 1; SELECT 2"));
        // `execute` is a name on PostgreSQL and MySQL; on SQL Server (and when the dialect is not known) it is a reserved word, a call
        Assert.Null(P.OutsideAccessError(L.Sql, "SELECT copy, call, execute, prepare, do FROM t", DataExplorerDialect.Postgres));
        Assert.Null(P.OutsideAccessError(L.Sql, "SELECT copy, call, prepare, do FROM t"));
        Assert.Equal("Read-only source: EXECUTE is not allowed", P.OutsideAccessError(L.Sql, "SELECT execute FROM t"));
        Assert.Null(P.OutsideAccessError(L.Redis, "FLUSHALL"));
        Assert.Null(P.OutsideAccessError(L.Elasticsearch, "DELETE /logs"));
    }

    [Fact]
    public void TheSqlServerWordsDependOnTheDialect()
    {
        foreach (var word in new[] { "SHUTDOWN", "KILL 5", "DBCC FREEPROCCACHE", "RECONFIGURE", "BACKUP DATABASE x", "RESTORE DATABASE x", "USE x", "WAITFOR DELAY 1", "CHECKPOINT" })
        {
            var q = $"SELECT 1 {word}";
            Assert.NotNull(P.OutsideAccessError(L.Sql, q));
            Assert.NotNull(P.OutsideAccessError(L.Sql, q, DataExplorerDialect.Mssql));
        }
        Assert.NotNull(P.OutsideAccessError(L.Sql, "SELECT 1 USE x", DataExplorerDialect.Mysql));
        Assert.NotNull(P.OutsideAccessError(L.Sql, "SELECT 1 KILL 5", DataExplorerDialect.Mysql));
        Assert.Null(P.OutsideAccessError(L.Sql, "SELECT 1 SHUTDOWN", DataExplorerDialect.Mysql));
        Assert.Null(P.OutsideAccessError(L.Sql, "SELECT backup, restore, checkpoint, use FROM t", DataExplorerDialect.Postgres));
        Assert.Null(P.OutsideAccessError(L.Sql, "SELECT backup, restore, checkpoint FROM t", DataExplorerDialect.Sqlite));
        // the functions are refused whatever the dialect
        Assert.NotNull(P.OutsideAccessError(L.Sql, "SELECT pg_sleep(1)", DataExplorerDialect.Postgres));
        Assert.NotNull(P.OutsideAccessError(L.Sql, "SELECT SLEEP(1)", DataExplorerDialect.Mysql));
    }

    [Fact]
    public void ReadOnlyError_CallsOutsideAccessError()
    {
        foreach (var q in new[] { "SELECT set_config('a','b',false)", "SELECT 1 KILL 5", "SELECT 1 EXEC sp_who", "SELECT * FROM OPENQUERY(a, b)", "SELECT nextval(x)", "SELECT lo_import(x)" })
        {
            Assert.NotNull(P.OutsideAccessError(L.Sql, q));
            Assert.NotNull(P.ReadOnlyError(L.Sql, q));
        }
    }

    [Fact]
    public void ReadOnlyError_TakesTheDialect_AndAWordIsAStatementInStatementPositionOnly()
    {
        const string q = "SELECT 1 USE otherdb";
        Assert.Null(P.ReadOnlyError(L.Sql, q, DataExplorerDialect.Postgres));
        Assert.Null(P.ReadOnlyError(L.Sql, q, DataExplorerDialect.Sqlite));
        Assert.Equal("Read-only source: USE is not allowed", P.ReadOnlyError(L.Sql, q, DataExplorerDialect.Mysql));
        Assert.Equal("Read-only source: USE is not allowed", P.ReadOnlyError(L.Sql, q, DataExplorerDialect.Mssql));
        Assert.Equal("Read-only source: USE is not allowed", P.ReadOnlyError(L.Sql, q));

        Assert.Null(P.ReadOnlyError(L.Sql, "SELECT id, backup FROM orders", DataExplorerDialect.Postgres));
        Assert.Equal("Read-only source: BACKUP is not allowed", P.ReadOnlyError(L.Sql, "SELECT a FROM orders BACKUP DATABASE x"));
        Assert.Equal("Read-only source: KILL is not allowed", P.ReadOnlyError(L.Sql, "SELECT a FROM orders WHERE b = 1 KILL 53", DataExplorerDialect.Mssql));
        Assert.Null(P.ReadOnlyError(L.Sql, "SELECT o.lock FROM orders o"));
        Assert.Equal("Read-only source: LOCK is not allowed", P.ReadOnlyError(L.Sql, "SELECT a FROM orders LOCK TABLES x"));

        // USE is a reserved word on SQL Server: with no dialect (or SQL Server) a USE index hint is read as the statement
        Assert.Null(P.ReadOnlyError(L.Sql, "SELECT * FROM orders USE INDEX (i)", DataExplorerDialect.Mysql));
        foreach (var text in new[] { "SELECT id, archive FROM orders", "SHOW CREATE TABLE orders", "SELECT [use] FROM orders" })
        {
            Assert.Null(P.ReadOnlyError(L.Sql, text));
            Assert.Equal(DataExplorerStatementKind.Read, P.StatementKind(L.Sql, text));
        }
    }

    [Fact]
    public void QueryTextFunctionError_NamesWhatItRefused()
    {
        Assert.Equal("This source restricts objects or columns: function query_to_xml is not allowed", P.QueryTextFunctionError(L.Sql, "SELECT query_to_xml('select 1', true, true, '')"));
        Assert.Equal("This source restricts objects or columns: sp_executesql is not allowed", P.QueryTextFunctionError(L.Sql, "EXEC sp_executesql N'select 1'"));
        Assert.Equal("This source restricts objects or columns: EXEC of query text is not allowed", P.QueryTextFunctionError(L.Sql, "EXEC ('select 1')"));
        Assert.Equal("This source restricts objects or columns: CREATE of a routine is not allowed", P.QueryTextFunctionError(L.Sql, "CREATE FUNCTION f() RETURNS int AS $$ select 1 $$ LANGUAGE sql"));
        Assert.Equal("This source restricts objects or columns: DO is not allowed", P.QueryTextFunctionError(L.Sql, "DO $$ BEGIN END $$"));
        Assert.Equal("This source restricts objects or columns: CALL is not allowed", P.QueryTextFunctionError(L.Sql, "CALL p()"));
        Assert.Equal("This source restricts objects or columns: PREPARE is not allowed", P.QueryTextFunctionError(L.Sql, "PREPARE s AS SELECT 1"));
        Assert.Contains("server-side JavaScript", P.QueryTextFunctionError(L.Json, "db.u.find({$where: \"1\"})"));
        Assert.Null(P.QueryTextFunctionError(L.Redis, "EVAL x 0"));
    }

    [Fact]
    public void QueryTextFunctionError_IsNoJudgeOfWritesOrObjects()
    {
        Assert.Null(P.QueryTextFunctionError(L.Sql, "DELETE FROM secret"));
        Assert.Null(P.QueryTextFunctionError(L.Sql, "SELECT pg_sleep(1)"));
        Assert.Null(P.QueryTextFunctionError(L.Sql, "SELECT prepare, do, call, execute, copy FROM t", DataExplorerDialect.Postgres));
        Assert.Null(P.QueryTextFunctionError(L.Sql, "SELECT prepare, do, call, copy FROM t"));
        Assert.Equal("This source restricts objects or columns: EXECUTE of query text is not allowed", P.QueryTextFunctionError(L.Sql, "SELECT execute FROM t"));
    }

    [Fact]
    public void ObjectsErrorAndMaskedColumnError_KeepCallingQueryTextFunctionError()
    {
        foreach (var q in new[] { "SELECT ts_rewrite('a'::tsquery, 'select 1')", "EXEC sp_prepexec @h, NULL, N'x'", "CREATE PROC p AS SELECT 1" })
        {
            var expected = P.QueryTextFunctionError(L.Sql, q);
            Assert.NotNull(expected);
            Assert.Equal(expected, P.ObjectsError(Opts(L.Sql, o => o.AllowedObjects = ["t"]), q));
            Assert.Equal(expected, P.MaskedColumnError(Opts(L.Sql, o => o.MaskColumns = ["email"]), q));
        }
    }

    [Fact]
    public void ATableColumnOrAliasOfTheNameOfARefusedFunctionStaysUsable()
    {
        var o = Opts(L.Sql, x => { x.AllowedObjects = ["dblink", "prepare", "sleep"]; x.ReadOnly = true; });
        foreach (var q in new[] { "SELECT * FROM dblink", "SELECT prepare, sleep FROM prepare", "SELECT a AS do, b AS call FROM sleep", "SELECT count(*) FROM dblink" })
        {
            Assert.Null(P.ReadOnlyError(L.Sql, q));
            Assert.Null(P.OutsideAccessError(L.Sql, q));
            Assert.Null(P.QueryTextFunctionError(L.Sql, q));
            Assert.Null(P.ObjectsError(o, q));
        }
    }

    [Fact]
    public void EveryNameOfTheOutsideAndSideEffectListsIsRefusedOnAReadOnlySource()
    {
        foreach (var name in P.SqlOutsideFunctionsPostgres.Concat(P.SqlOutsideFunctionsMysql).Concat(P.SqlOutsideFunctionsSqlite).Concat(P.SqlSideEffectFunctions))
        {
            foreach (var q in new[] { $"SELECT {name}('x')", $"SELECT {name.ToUpperInvariant()}\n('x')", $"SELECT {name} /* c */ ('x')", $"SELECT \"{name}\"('x')", $"SELECT x.{name}('x')" })
            {
                var message = $"Read-only source: function {name} is not allowed";
                Assert.Equal(message, P.ReadOnlyError(L.Sql, q));
                Assert.Equal(message, P.OutsideAccessError(L.Sql, q));
                Assert.Equal(DataExplorerStatementKind.OtherWrite, P.StatementKind(L.Sql, q));
            }
        }
    }

    [Fact]
    public void EveryNameOfTheQueryTextListsIsRefusedOnARestrictedSource()
    {
        foreach (var name in P.SqlQueryTextFunctionsPostgres.Concat(P.SqlDblinkFunctions).Concat(P.SqlQueryTextFunctionsMssql))
        {
            foreach (var q in new[] { $"SELECT {name}('x')", $"SELECT * FROM {name.ToUpperInvariant()} /* c */ ('x') t", $"SELECT * FROM pg_catalog . \"{name}\" ('x')", $"SELECT {name}\n-- c\n('x')" })
            {
                Assert.Contains(name, P.QueryTextFunctionError(L.Sql, q));
            }
        }
        foreach (var name in P.SqlQueryTextProceduresMssql)
        {
            Assert.Contains(name, P.QueryTextFunctionError(L.Sql, $"EXEC {name} N'select 1'"));
            Assert.Contains(name, P.QueryTextFunctionError(L.Sql, $"DECLARE @p sysname = N'{name}' SELECT 1 FROM {name}"));
        }
        foreach (var name in new[] { "crosstab9", "pg_logical_slot_future_changes", "dm_exec_requests", "dm_os_wait_stats", "xp_regwrite", "pragma_database_list" })
        {
            Assert.Contains(name, P.QueryTextFunctionError(L.Sql, $"SELECT * FROM {name}()"));
        }
        foreach (var name in new[] { "lo_whatever", "pg_ls_future", "pg_advisory_future", "pg_try_advisory_future", "dblink_future", "pg_sleep_future", "pg_background_future" })
        {
            Assert.Equal($"Read-only source: function {name} is not allowed", P.ReadOnlyError(L.Sql, $"SELECT {name}(1)"));
        }
    }

    [Fact]
    public void EveryRefusedFunctionNameIsRefusedByTheObjectAndMaskChecksToo()
    {
        foreach (var name in P.SqlQueryTextFunctionsPostgres.Concat(P.SqlDblinkFunctions).Concat(P.SqlQueryTextFunctionsMssql))
        {
            Assert.Contains(name, P.ObjectsError(Opts(L.Sql, o => o.AllowedObjects = ["t"]), $"SELECT {name}('x')"));
            Assert.Contains(name, P.MaskedColumnError(Opts(L.Sql, o => o.MaskColumns = ["email"]), $"SELECT * FROM {name}('x')"));
        }
        // A name that is not called is no function
        Assert.Null(P.ObjectsError(Opts(L.Sql, o => o.AllowedObjects = ["t"]), "SELECT dblink, query_to_xml FROM t"));
        Assert.Null(P.ReadOnlyError(L.Sql, "SELECT load_file, readfile FROM t"));
    }

    [Fact]
    public void TheCountQueryOfAWriteIsOneReadAroundTheConditionOnLinesOfItsOwn()
    {
        Assert.Equal(new DataExplorerWriteEstimate("t", "SELECT COUNT(*) FROM t WHERE (\nid = 1\n)"), P.WriteEstimateQuery(L.Sql, "DELETE FROM t WHERE id = 1"));
        Assert.Equal("SELECT COUNT(*) FROM t WHERE (\nid = 1 -- x\n)", P.WriteEstimateQuery(L.Sql, "DELETE FROM t WHERE id = 1 -- x")?.CountQuery);
        Assert.Equal("SELECT COUNT(*) FROM t", P.WriteEstimateQuery(L.Sql, "DELETE FROM t")?.CountQuery);
    }

    [Fact]
    public void EveryCountItReturnsPassesTheChecksAndIsOneStatementUnderEveryReading()
    {
        var inputs = new[]
        {
            "DELETE FROM t WHERE id = 1", "DELETE FROM t WHERE id = 1 -- x", "DELETE FROM t WHERE a = 1 /* c */", "UPDATE t SET a = 1 WHERE id IN (SELECT id FROM u WHERE b = 2)",
            "DELETE FROM t WHERE name = 'a;b'", "DELETE FROM t WHERE a = 1 SHUTDOWN", "DELETE FROM t WHERE (a = 1", "DELETE FROM t WHERE a = 1)", "DELETE FROM t WHERE a = 1) OR (1 = 1",
            "DELETE FROM t WHERE pg_sleep(1) IS NULL", "DELETE FROM t WHERE a = 1 KILL 5", "DELETE FROM t WHERE a = '\\' ) ; DROP TABLE u; --'", "DELETE FROM t WHERE a = 1 -- )\n) OR (1=1",
            "DELETE FROM t WHERE a = 'a\\'' ; DROP TABLE u; --'", "DELETE FROM t WHERE a = 'x\\'; DROP TABLE u; -- '", "DELETE FROM t WHERE x=1\nGO\nDELETE FROM u",
            "DELETE FROM t WHERE id = 1 DROP TABLE u", "DELETE FROM t WHERE id = 1 /* ; */ DROP TABLE u", "DELETE FROM t WHERE id = 1 -- x\nDROP TABLE u",
            "UPDATE t SET a = 1 WHERE id = 1 EXEC sp_who", "UPDATE t SET a = 1 DROP TABLE u WHERE id = 1", "DELETE FROM t WHERE id = 1 delete from u",
            "DELETE FROM t WHERE a = $$ x $$ DROP TABLE u", "DELETE FROM [t] WHERE a = 1 DROP TABLE u",
        };
        var estimates = 0;
        foreach (var input in inputs)
        {
            foreach (var dialect in PolicyHelpers.Dialects)
            {
                var estimate = P.WriteEstimateQuery(L.Sql, input, dialect);
                if (estimate is null) continue;
                estimates++;
                var q = estimate.CountQuery;
                Assert.Null(P.ReadOnlyError(L.Sql, q));
                Assert.Null(P.OutsideAccessError(L.Sql, q, dialect));
                Assert.Null(P.QueryTextFunctionError(L.Sql, q, dialect));
                Assert.Equal(DataExplorerStatementKind.Read, P.StatementKind(L.Sql, q));
                foreach (var d in PolicyHelpers.Dialects) Assert.Single(P.SplitSqlStatements(q, d));
            }
        }
        Assert.True(estimates > 10);
    }

    [Fact]
    public void ATextTheReadOnlyCheckAcceptsIsAReadForStatementKind()
    {
        var inputs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var section in new[] { "policyRegressions", "writeKinds", "confirmationEstimates" })
        {
            foreach (var v in DataExplorerVectors.Section(section))
            {
                if (DataExplorerVectors.Str(v, "language") == "sql") inputs.Add(v!["input"]!.GetValue<string>());
            }
        }
        foreach (var v in DataExplorerVectors.Section("sqlStatements")) inputs.Add(v!["input"]!.GetValue<string>());
        var accepted = 0;
        foreach (var input in inputs)
        {
            if (P.ReadOnlyError(L.Sql, input) is not null) continue;
            accepted++;
            Assert.True(P.StatementKind(L.Sql, input) == DataExplorerStatementKind.Read, input);
            Assert.True(P.OutsideAccessError(L.Sql, input) is null, input);
        }
        Assert.True(accepted > 50);
    }

    [Fact]
    public void ABlockOrRoutineInOnePieceIsAsSevereAsTheWorstThingInIt()
    {
        const string piece = "IF 1=0 BEGIN SELECT 1; DELETE FROM b; END";
        foreach (var dialect in new DataExplorerDialect?[] { DataExplorerDialect.Mssql, null }) Assert.Equal([piece], P.SplitSqlStatements(piece, dialect));
        Assert.Equal(DataExplorerStatementKind.Delete, P.StatementKind(L.Sql, piece));
        Assert.Equal(DataExplorerStatementKind.Ddl, P.StatementKind(L.Sql, "IF 1=0 BEGIN SELECT 1; DELETE FROM b; DROP TABLE c; END"));

        const string routine = "CREATE FUNCTION f() RETURNS int LANGUAGE sql AS 'select 1'; DELETE FROM audit";
        Assert.Equal([routine], P.SplitSqlStatements(routine, DataExplorerDialect.Postgres));
        Assert.Equal(DataExplorerStatementKind.Ddl, P.StatementKind(L.Sql, routine));

        Assert.Equal(DataExplorerStatementKind.Read, P.StatementKind(L.Sql, "IF 1=1 BEGIN SELECT 'DELETE FROM a' /* DROP TABLE b */; END"));
        Assert.Equal(DataExplorerStatementKind.Read, P.StatementKind(L.Sql, "SELECT 1; SELECT 2"));
    }

    [Fact]
    public void TheObjectsOfAWriteIncludeItsTarget_AndAWriteWithAnUnknownTargetHasNoObjects()
    {
        var o = Opts(L.Sql, x => x.AllowedObjects = ["orders"]);
        Assert.Contains("secret", P.QueryObjects(L.Sql, "DELETE TOP (10) secret")!);
        Assert.Contains("orders", P.QueryObjects(L.Sql, "TRUNCATE TABLE orders, secret")!);
        Assert.Contains("secret", P.QueryObjects(L.Sql, "TRUNCATE TABLE orders, secret")!);
        Assert.Contains("secret", P.QueryObjects(L.Sql, "ALTER TABLE orders RENAME TO secret")!);
        Assert.Contains("secret", P.QueryObjects(L.Sql, "GRANT SELECT ON secret TO x")!);
        Assert.Null(P.QueryObjects(L.Sql, "DROP INDEX i"));
        Assert.Null(P.QueryObjects(L.Sql, "PRAGMA table_info(secret)"));
        Assert.Equal("This source only accepts queries that name the objects they read", P.ObjectsError(o, "DROP INDEX i"));
        Assert.Equal("'secret' is not available on this source", P.ObjectsError(o, "DELETE secret WHERE 1=1"));
    }

    [Fact]
    public void Mongo_AMaskedFieldReadUnderAnotherNameIsRefused()
    {
        var masked = Opts(L.Json, o => o.MaskColumns = ["email"]);
        const string message = "Masked column 'email' can only be selected by its own name";
        Assert.Equal(message, P.MaskedColumnError(masked, "db.u.aggregate([{$project: {e: '$email'}}])"));
        Assert.Equal(message, P.MaskedColumnError(masked, "db.u.distinct('email')"));
        Assert.Equal(message, P.MaskedColumnError(masked, "db.u.aggregate([{$project: {e: '$user.email.address'}}])"));
        Assert.Contains("$$ROOT", P.MaskedColumnError(masked, "db.u.aggregate([{$group: {_id: null, d: {$push: '$$ROOT'}}}])"));
        Assert.Contains("$replaceRoot", P.MaskedColumnError(masked, "db.u.aggregate([{$replaceRoot: {newRoot: \"$a\"}}])"));
        Assert.Contains("cannot be read", P.MaskedColumnError(masked, "db.u.find("));
        Assert.Null(P.MaskedColumnError(masked, "db.u.find({email: 'a'}, {email: 1})"));
        // A source with allowed objects only is not asked for masks
        Assert.Null(P.MaskedColumnError(Opts(L.Json, o => o.AllowedObjects = ["u"]), "db.u.aggregate([{$project: {e: '$email'}}])"));
    }

    [Fact]
    public void Elasticsearch_AMaskedFieldInAPlaceThatReturnsItUnderAnotherKeyIsRefused()
    {
        var es = Opts(L.Elasticsearch, o => o.MaskColumns = ["email"]);
        const string message = "Masked column 'email' can only be selected by its own name";
        Assert.Equal(message, P.MaskedColumnError(es, "GET /u/_search\n{\"aggs\":{\"x\":{\"terms\":{\"field\":\"email\"}}}}"));
        Assert.Equal(message, P.MaskedColumnError(es, "GET /u/_search\n{\"sort\":[{\"email\":\"asc\"}]}"));
        Assert.Equal("This source masks columns: script_fields is not allowed", P.MaskedColumnError(es, "GET /u/_search\n{\"script_fields\":{\"x\":{\"script\":\"1\"}}}"));
        Assert.Equal("This source masks columns: _sql is not allowed", P.MaskedColumnError(es, "GET /_sql?format=txt\n{\"query\":\"select 1\"}"));
        Assert.Equal("This source masks columns: a body that is not JSON is not allowed", P.MaskedColumnError(es, "GET /u/_search\n{\"query\":"));
        Assert.Null(P.MaskedColumnError(es, "GET /u/_search\n{\"query\":{\"term\":{\"email\":\"x\"}}}"));
        Assert.Null(P.MaskedColumnError(es, "GET /u/_search\n{\"aggs\":{\"x\":{\"terms\":{\"field\":\"status\"}}}}"));
    }

    [Fact]
    public void Elasticsearch_TheIndexPartIsDecodedUpToThreeTimesAndSplitAtTheComma()
    {
        var es = Opts(L.Elasticsearch, o => o.AllowedObjects = ["orders*"]);
        Assert.Equal(["orders", "secret"], P.QueryObjects(L.Elasticsearch, "GET /orders%2Csecret/_search"));
        Assert.Equal(["orders", "secret"], P.QueryObjects(L.Elasticsearch, "GET /orders%252Csecret/_search"));
        Assert.Equal(["orders", "secret"], P.QueryObjects(L.Elasticsearch, "GET /orders%25252Csecret/_search"));
        Assert.Null(P.QueryObjects(L.Elasticsearch, "GET /orders%2525252Csecret/_search"));
        Assert.Null(P.QueryObjects(L.Elasticsearch, "GET /orders%2F..%2Fsecret/_search"));
        Assert.Equal("'secret' is not available on this source", P.ObjectsError(es, "GET /orders%2Csecret/_search"));
        Assert.Null(P.ObjectsError(es, "GET /orders*/_search"));
        Assert.Equal("This source only accepts queries that name the objects they read", P.ObjectsError(es, "GET /_all/_search"));
        Assert.Contains("is not allowed", P.ReadOnlyError(L.Elasticsearch, "POST /logs/%5Fdoc/_search"));
    }

    [Fact]
    public void NamesMatchCaseSensitivelyOutsideSqlAndCaseInsensitivelyInSql()
    {
        Assert.False(P.IsObjectAllowed("ORDERS", ["orders"], L.Json));
        Assert.True(P.IsObjectAllowed("ORDERS", ["orders"], L.Sql));
        Assert.True(P.IsObjectAllowed("ORDERS", ["orders"]));
        Assert.False(P.IsObjectAllowed("RATES:x", ["rates:*"], L.Redis));
        foreach (var language in new[] { L.Json, L.Shell, L.Redis, L.Elasticsearch })
        {
            Assert.False(P.IsObjectAllowed("secret.orders", ["orders"], language));
            Assert.True(P.IsObjectAllowed("orders", ["orders"], language));
            Assert.True(P.IsObjectAllowed("secret.orders", ["*.orders"], language));
        }
        Assert.True(P.IsObjectAllowed("secret.orders", ["orders"], L.Sql));
        Assert.True(P.IsObjectAllowed("secret.orders", ["orders"]));
    }

    [Fact]
    public void Redis_APatternWithABracketOrABackslashAndTheCommandsThatNameNoKeyAreRefusedUnderAllowedObjects()
    {
        var redis = Opts(L.Redis, o => o.AllowedObjects = ["rates:*"]);
        foreach (var q in new[] { "KEYS rates:*[:x", "KEYS rates:\\*", "SCAN 0 MATCH rates:*[a", "FLUSHDB", "FLUSHALL", "RANDOMKEY", "EVAL \"x\" 0" })
        {
            Assert.Equal("This source only accepts queries that name the objects they read", P.ObjectsError(redis, q));
        }
        Assert.Null(P.ObjectsError(redis, "KEYS rates:*"));
    }

    [Fact]
    public void Redis_ReadCommandsScansAndKeys()
    {
        foreach (var q in new[] { "STRLEN k", "GETRANGE k 0 1", "HMGET h a", "HLEN h", "HEXISTS h a", "LINDEX l 0", "SISMEMBER s a", "ZREVRANGE z 0 1", "ZCARD z", "ZSCORE z a",
                     "HSCAN h 0", "SSCAN s 0", "ZSCAN z 0", "XRANGE s - +", "OBJECT ENCODING k", "object idletime k", "OBJECT REFCOUNT k", "OBJECT FREQ k", "MEMORY USAGE k" })
        {
            Assert.Null(P.ReadOnlyError(L.Redis, q));
        }
        foreach (var q in new[] { "OBJECT HELP", "OBJECT", "MEMORY PURGE", "MEMORY", "SET a 1" }) Assert.NotNull(P.ReadOnlyError(L.Redis, q));

        var o = Opts(L.Redis, x => x.AllowedObjects = ["rates:*"]);
        Assert.Null(P.ObjectsError(o, "OBJECT ENCODING rates:usd"));
        Assert.Contains("secret", P.ObjectsError(o, "MEMORY USAGE secret"));
        Assert.Contains("secret", P.ObjectsError(o, "HSCAN secret 0"));

        Assert.NotNull(P.ObjectsError(o, "SCAN 0 MATCH rates:* MATCH *"));
        Assert.Equal("Read-only source: SCAN with MATCH given twice is not allowed", P.ReadOnlyError(L.Redis, "SCAN 0 MATCH rates:* MATCH *"));
        Assert.Equal("Read-only source: HSCAN with COUNT given twice is not allowed", P.ReadOnlyError(L.Redis, "HSCAN h 0 COUNT 1 COUNT 2"));
        Assert.Null(P.ReadOnlyError(L.Redis, "SCAN 0 MATCH a COUNT 10 TYPE string"));
        Assert.Null(P.ObjectsError(o, "SCAN 0 MATCH rates:* COUNT 10"));
        Assert.Equal("This source only accepts queries that name the objects they read", P.ObjectsError(o, "SCAN 0"));
        Assert.Null(P.ObjectsError(o, "KEYS rates:*"));
        Assert.Null(P.ObjectsError(o, "KEYS rates:usd*"));
        Assert.Contains("'*'", P.ObjectsError(o, "KEYS *"));
        Assert.Equal("This source only accepts queries that name the objects they read", P.ObjectsError(o, "KEYS"));
    }

    [Fact]
    public void Mongo_ThePolicyReadsThroughTheQueryReader()
    {
        Assert.Contains("position", P.ReadOnlyError(L.Json, "db.users.find("));
        Assert.Contains("position", P.ReadOnlyError(L.Json, "db.users.find({a: new Date()})"));
        Assert.Contains("Read-only source", P.ReadOnlyError(L.Json, "db.users.updateOne({}, {$set: {a: 1}})"));
        foreach (var q in new[] { "show dbs", "show databases", "show collections", "db.getCollection('a-b').find({})", "db.users.estimatedDocumentCount()" }) Assert.Null(P.ReadOnlyError(L.Json, q));
        foreach (var q in new[] { "db.u.aggregate([{$out: \"x\"}])", "db.u.aggregate([{\"\\u0024merge\": {into: \"x\"}}])", "db.u.aggregate([{$match: {}}, {\"$out\": \"x\"}])" })
        {
            Assert.Equal("Read-only source: $out and $merge are not allowed", P.ReadOnlyError(L.Json, q));
        }
        var o = Opts(L.Json, x => x.AllowedObjects = ["users"]);
        Assert.Null(P.ObjectsError(o, "db.getCollection('users').find({})"));
        Assert.Contains("secrets", P.ObjectsError(o, "db.getCollection('secrets').find({})"));
        Assert.Equal("This source only accepts queries that name the objects they read", P.ObjectsError(o, "db.users.find("));
        Assert.Null(P.ObjectsError(o, "show collections"));
    }

    private static (List<string>? Collections, string? Error) Collections(string text)
    {
        var parsed = MongoQueryParser.Parse(text);
        Assert.False(parsed.IsError, parsed.Error);
        return P.MongoQueryCollections(parsed.Query!);
    }

    [Fact]
    public void Mongo_TheCollectionsComeFromTheParsedQuery()
    {
        Assert.Equal([], Collections("show collections").Collections);
        Assert.Equal(["a"], Collections("db.a.find({})").Collections);
        Assert.Equal(
            ["a", "b", "c", "d", "e", "f", "g"],
            Collections("db.a.aggregate([{$lookup: {from: 'b', as: 'x', pipeline: [{$unionWith: {coll: 'c', pipeline: [{$graphLookup: {from: 'd', startWith: '$a', connectFromField: 'a', connectToField: 'b', as: 'g'}}]}}]}}, {$facet: {f: [{$lookup: {from: 'e', as: 'y'}}]}}, {$merge: {into: 'f'}}, {$out: {coll: 'g'}}])").Collections);
        Assert.Contains("$lookup", Collections("db.a.aggregate([{$lookup: {from: 5, as: 'x'}}])").Error);
        Assert.Contains("another database", Collections("db.a.aggregate([{$out: {db: 'x', coll: 'y'}}])").Error);
        Assert.Contains("another database", P.ObjectsError(Opts(L.Json, o => o.AllowedObjects = ["a"]), "db.a.aggregate([{$out: {db: 'x', coll: 'a'}}])"));
    }

    [Fact]
    public void ObjectAllowedAndTheQueryCheckAreOneRule()
    {
        string[] patterns = ["users", "dbo.users", "dbo.*", "public.u*", "*.users", "U*", "sales.*.orders", "other.dbo.users", "*"];
        string[] names = ["users", "Users", "dbo.users", "DBO.Users", "otherdb.dbo.users", "other.dbo.users", "public.users", "public.orders", "sales.eu.orders", "orders"];
        foreach (var pattern in patterns)
        {
            foreach (var name in names)
            {
                // SQLite ignores ASCII case like the pattern rule does (`public` is reserved in T-SQL, PostgreSQL compares the pattern exactly); a source with no dialect must pass every reading, MySQL's case-sensitive one included
                var decided = P.ObjectsError(Opts(L.Sql, o => { o.AllowedObjects = [pattern]; o.Dialect = DataExplorerDialect.Sqlite; }), $"SELECT * FROM {name}") is null;
                var parts = name.Split('.');
                var label = parts[^1];
                var objects = new List<DataExplorerObject> { new() { Name = name, Label = label, Type = "table" } };
                if (parts.Length > 1) objects.Add(new DataExplorerObject { Name = name, Namespace = parts[^2], Label = label, Type = "table" });
                foreach (var obj in objects)
                {
                    Assert.True(decided == P.ObjectAllowed(obj, Opts(L.Sql, o => o.AllowedObjects = [pattern])), $"{pattern} vs {name} namespace {obj.Namespace}");
                }
                Assert.True(decided == P.IsObjectAllowed(name, [pattern]), $"{pattern} vs {name}");
            }
        }
    }

    [Fact]
    public void ObjectAllowed_MatchesTheNameTheLabelOrTheQualifiedLabel_AndNeverALabelAlone()
    {
        var obj = new DataExplorerObject { Name = "public.users", Namespace = "public", Label = "users", Type = "table" };
        Assert.True(P.ObjectAllowed(obj, Opts()));
        Assert.True(P.ObjectAllowed(obj, Opts(L.Sql, o => o.AllowedObjects = [])));
        Assert.True(P.ObjectAllowed(obj, Opts(L.Sql, o => o.AllowedObjects = ["public.users"])));
        Assert.True(P.ObjectAllowed(obj, Opts(L.Sql, o => o.AllowedObjects = ["users"])));
        Assert.True(P.ObjectAllowed(new DataExplorerObject { Name = "u1", Namespace = "public", Label = "users", Type = "table" }, Opts(L.Sql, o => o.AllowedObjects = ["public.users"])));
        Assert.True(P.ObjectAllowed(obj, Opts(L.Sql, o => o.AllowedObjects = ["public.*"])));
        Assert.False(P.ObjectAllowed(obj, Opts(L.Sql, o => o.AllowedObjects = ["orders"])));
        Assert.False(P.ObjectAllowed(obj, Opts(L.Sql, o => o.AllowedObjects = ["other.users"])));
        Assert.False(P.ObjectAllowed(new DataExplorerObject { Name = "secret", Label = "users", Type = "table" }, Opts(L.Sql, o => o.AllowedObjects = ["users"])));
        Assert.False(P.ObjectAllowed(new DataExplorerObject { Name = "x.secret", Namespace = "x", Label = "users", Type = "table" }, Opts(L.Sql, o => o.AllowedObjects = ["x.users"])));
    }

    [Fact]
    public void FilterSchema_UsesObjectAllowedForTablesWithANamespace_AndDropsColumnsByTableAndByLastPart()
    {
        var schema = new DataExplorerSchemaResult
        {
            Source = "s",
            Tables =
            [
                new DataExplorerSchemaTable { Name = "public.users", Namespace = "public", Type = "table" },
                new DataExplorerSchemaTable { Name = "public.orders", Namespace = "public", Type = "table" },
                new DataExplorerSchemaTable { Name = "plain", Type = "table" },
            ],
        };
        List<string> Names(Action<DataExplorerProviderOptions> o) => P.FilterSchema(schema, Opts(L.Sql, o)).Tables.Select(t => t.Name).ToList();
        Assert.Equal(["public.users"], Names(o => o.AllowedObjects = ["users"]));
        Assert.Equal(["public.orders"], Names(o => o.AllowedObjects = ["public.o*"]));
        Assert.Equal(["plain"], Names(o => o.AllowedObjects = ["plain"]));
        Assert.Equal(["public.users", "public.orders", "plain"], Names(_ => { }));

        var withColumns = new DataExplorerSchemaResult
        {
            Source = "s",
            Tables =
            [
                new DataExplorerSchemaTable { Name = "public.users", Type = "table", Columns = [new() { Name = "id", Type = "int" }, new() { Name = "ssn", Type = "text" }] },
                new DataExplorerSchemaTable { Name = "public.orders", Type = "table", Columns = [new() { Name = "id", Type = "int" }, new() { Name = "ssn", Type = "text" }] },
            ],
        };
        var one = P.FilterSchema(withColumns, Opts(L.Sql, o => o.DropColumns = ["users.ssn"]));
        Assert.Equal([["id"], ["id", "ssn"]], one.Tables.Select(t => t.Columns.Select(c => c.Name).ToList()).ToList());
        var any = P.FilterSchema(withColumns, Opts(L.Sql, o => o.DropColumns = ["*.ssn"]));
        Assert.Equal([["id"], ["id"]], any.Tables.Select(t => t.Columns.Select(c => c.Name).ToList()).ToList());

        // Another database's table is never shown for a schema pattern, as the query is refused too
        var other = new DataExplorerSchemaResult
        {
            Source = "s",
            Tables =
            [
                new DataExplorerSchemaTable { Name = "otherdb.dbo.users", Namespace = "dbo", Type = "table" },
                new DataExplorerSchemaTable { Name = "dbo.users", Namespace = "dbo", Type = "table" },
            ],
        };
        Assert.Equal(["dbo.users"], P.FilterSchema(other, Opts(L.Sql, o => o.AllowedObjects = ["dbo.users"])).Tables.Select(t => t.Name));
        Assert.NotNull(P.ObjectsError(Opts(L.Sql, o => o.AllowedObjects = ["dbo.users"]), "SELECT * FROM otherdb.dbo.users"));
    }

    [Fact]
    public void FilterListing_ListsOnlyTheCollectionsAMongoSourceCouldRead()
    {
        var o = Opts(L.Json, x => x.AllowedObjects = ["orders"]);
        var listing = new DataExplorerResult
        {
            Source = "m",
            Columns = ["name"],
            Rows = [new Dictionary<string, object> { ["name"] = "orders" }, new Dictionary<string, object> { ["name"] = "secret.orders" }, new Dictionary<string, object> { ["name"] = "admin" }],
            RowCount = 3,
        };
        var filtered = P.FilterListing(listing, o, "  SHOW   collections");
        Assert.Single(filtered.Rows!);
        Assert.Equal(1, filtered.RowCount);
    }
}

public class DataExplorerPolicyResultTests
{
    private static DataExplorerProviderOptions Opts(DataExplorerLanguage language = L.Sql, Action<DataExplorerProviderOptions>? configure = null) => PolicyHelpers.Opts(language, configure);

    private static object? Json(object? value) => value is null ? null : JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(value));

    private static string Text(object? value) => System.Text.Json.JsonSerializer.Serialize(value);

    [Fact]
    public void Sql_ADottedPatternMatchesAResultColumnByItsLastPart_InRowsOfArraysAndOfObjects()
    {
        foreach (var pattern in new[] { "ssn", "users.ssn", "*.ssn", "SSN", "users.SSN" })
        {
            var array = P.ApplyColumnPolicy(new DataExplorerResult { Source = "s", Columns = ["id", "ssn"], Rows = [new object?[] { 1, "123" }] }, Opts(L.Sql, o => o.MaskColumns = [pattern]));
            Assert.Equal("""[[1,"***"]]""", Text(array.Rows));
            var obj = P.ApplyColumnPolicy(new DataExplorerResult { Source = "s", Rows = [new Dictionary<string, object> { ["id"] = 1, ["ssn"] = "123" }] }, Opts(L.Sql, o => o.MaskColumns = [pattern]));
            Assert.Equal("""[{"id":1,"ssn":"***"}]""", Text(obj.Rows));
            var dropped = P.ApplyColumnPolicy(new DataExplorerResult { Source = "s", Columns = ["id", "ssn"], Rows = [new object?[] { 1, "123" }] }, Opts(L.Sql, o => o.DropColumns = [pattern]));
            Assert.Equal(["id"], dropped.Columns!);
            Assert.Equal("[[1]]", Text(dropped.Rows));
        }
    }

    [Fact]
    public void Sql_APatternThatEndsInAWildcardNamesNoColumnOfAResult()
    {
        var result = P.ApplyColumnPolicy(new DataExplorerResult { Source = "s", Columns = ["id", "ssn"], Rows = [new object?[] { 1, "123" }] }, Opts(L.Sql, o => o.MaskColumns = ["users.*"]));
        Assert.Equal("""[[1,"123"]]""", Text(result.Rows));
    }

    [Fact]
    public void Sql_AJsonColumnIsMaskedAsADocument()
    {
        var result = P.ApplyColumnPolicy(
            new DataExplorerResult { Source = "s", Columns = ["id", "data"], Rows = [new object?[] { 1, """{"contact":{"email":"a@b.c","name":"n"}}""" }] },
            Opts(L.Sql, o => o.MaskColumns = ["contact.email"]));
        Assert.Equal("""[[1,"{\u0022contact\u0022:{\u0022email\u0022:\u0022***\u0022,\u0022name\u0022:\u0022n\u0022}}"]]""", Text(result.Rows));
    }

    [Fact]
    public void Documents_ADottedPatternIsAPath()
    {
        foreach (var pattern in new[] { "email", "contact.email", "*.email", "contact.*", "CONTACT.EMAIL" })
        {
            var row = new Dictionary<string, object>
            {
                ["name"] = "n",
                ["contact"] = new Dictionary<string, object> { ["email"] = "a@b.c", ["phone"] = "1" },
                ["other"] = new Dictionary<string, object> { ["email"] = "x" },
            };
            var result = P.ApplyColumnPolicy(new DataExplorerResult { Source = "s", Rows = [row] }, Opts(L.Shell, o => o.MaskColumns = [pattern]));
            var json = (JsonObject)Json(result.Rows![0])!;
            Assert.Equal("***", json["contact"]!["email"]!.GetValue<string>());
            Assert.Equal("n", json["name"]!.GetValue<string>());
            if (pattern is "contact.email" or "CONTACT.EMAIL")
            {
                Assert.Equal("1", json["contact"]!["phone"]!.GetValue<string>());
                Assert.Equal("x", json["other"]!["email"]!.GetValue<string>());
            }
            if (pattern == "contact.*")
            {
                Assert.Equal("***", json["contact"]!["phone"]!.GetValue<string>());
                Assert.Equal("x", json["other"]!["email"]!.GetValue<string>());
            }
        }
    }

    [Fact]
    public void Documents_ADottedPatternDropsTheNestedKey()
    {
        var result = P.ApplyColumnPolicy(
            new DataExplorerResult { Source = "s", Rows = [new Dictionary<string, object> { ["contact"] = new Dictionary<string, object> { ["email"] = "a@b.c", ["phone"] = "1" } }] },
            Opts(L.Shell, o => o.DropColumns = ["contact.email"]));
        Assert.Equal("""[{"contact":{"phone":"1"}}]""", Text(result.Rows));
    }

    [Fact]
    public void Elasticsearch_AFlattenedKeyOfTheFieldsResponseIsMaskedByTheLastPartThePathAndAPatternOverIt()
    {
        foreach (var pattern in new[] { "email", "contact.email", "*.email", "contact.*" })
        {
            var result = P.ApplyColumnPolicy(
                new DataExplorerResult
                {
                    Source = "s",
                    Rows = [new Dictionary<string, object> { ["fields"] = new Dictionary<string, object> { ["contact.email"] = new List<object> { "a@b.c" }, ["status"] = new List<object> { "paid" } } }],
                },
                Opts(L.Elasticsearch, o => o.MaskColumns = [pattern]));
            Assert.Equal("""[{"fields":{"contact.email":"***","status":["paid"]}}]""", Text(result.Rows));
        }
    }

    [Fact]
    public void Elasticsearch_AHitUnderSourceIsMaskedByAPathFromTheHit()
    {
        var hit = new Dictionary<string, object> { ["_source"] = new Dictionary<string, object> { ["contact"] = new Dictionary<string, object> { ["email"] = "a@b.c" } } };
        var result = P.ApplyColumnPolicy(
            new DataExplorerResult { Source = "s", Rows = [new Dictionary<string, object> { ["hits"] = new Dictionary<string, object> { ["hits"] = new List<object> { hit } } }] },
            Opts(L.Elasticsearch, o => o.MaskColumns = ["contact.email"]));
        Assert.Contains("\"email\":\"***\"", Text(result.Rows));
    }

    [Fact]
    public void AJsonNodeAndAJsonElementInACellAreMaskedToo()
    {
        var o = Opts(L.Shell, x => x.MaskColumns = ["email"]);
        var node = JsonNode.Parse("""{"a":{"email":"x","n":1},"email":"y"}""")!;
        var element = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>("""{"b":{"email":"z"}}""");
        var result = P.ApplyColumnPolicy(
            new DataExplorerResult { Source = "s", Rows = [new Dictionary<string, object> { ["doc"] = node, ["el"] = element }, node.DeepClone()] }, o);
        Assert.Equal("""[{"doc":{"a":{"email":"***","n":1},"email":"***"},"el":{"b":{"email":"***"}}},{"a":{"email":"***","n":1},"email":"***"}]""", Text(result.Rows));
        // The input is not changed
        Assert.Equal("x", node["a"]!["email"]!.GetValue<string>());
    }

    [Fact]
    public void AJsonDocumentTooDeepToReadIsWithheld()
    {
        var deep = string.Concat(Enumerable.Repeat("{\"a\":", 700)) + "1" + new string('}', 700);
        var result = P.ApplyColumnPolicy(new DataExplorerResult { Source = "s", Columns = ["data"], Rows = [new object?[] { deep }] }, Opts(L.Sql, o => o.MaskColumns = ["email"]));
        Assert.Equal("""[["***"]]""", Text(result.Rows));
    }
}

/// <summary>The hostile inputs of the policy at a size n, shared by the heavy test (200,000 characters) and its small twin that runs on every pull request.</summary>
internal static class HostileInputCases
{
    private const int N = PolicyHelpers.N;

    private static DataExplorerProviderOptions Opts(DataExplorerLanguage language, Action<DataExplorerProviderOptions>? configure = null) => PolicyHelpers.Opts(language, configure);

    internal static void Run(int n, Action<string, Action> within)
    {
        var inputs = new Dictionary<string, string>
        {
            ["unterminated string"] = "SELECT '" + new string('a', n),
            ["unterminated block comment"] = "SELECT /*" + new string(' ', n),
            ["unterminated nested comment"] = "SELECT " + string.Concat(Enumerable.Repeat("/*", n / 2)),
            ["unterminated dollar quote"] = "SELECT $$" + new string('a', n),
            ["many dollar signs"] = "SELECT " + new string('$', n),
            ["many dollar tags"] = "SELECT " + string.Concat(Enumerable.Repeat("$a$ ", n / 4)),
            ["run of semicolons"] = new string(';', n),
            ["run of parentheses"] = "SELECT " + new string('(', n),
            ["run of closing parentheses"] = "SELECT " + new string(')', n),
            ["nested calls"] = "SELECT " + string.Concat(Enumerable.Repeat("a(", n / 2)),
            ["run of single quotes"] = "SELECT " + new string('\'', n),
            ["run of double quotes"] = "SELECT " + new string('"', n),
            ["run of backticks"] = "SELECT " + new string('`', n),
            ["run of backslashes"] = "SELECT '" + new string('\\', n),
            ["run of brackets"] = "SELECT " + new string('[', n),
            ["run of block comments"] = string.Concat(Enumerable.Repeat("/**/", n / 4)) + "SELECT 1",
            ["run of mysql executable comments"] = string.Concat(Enumerable.Repeat("/*!", n / 3)),
            ["run of line comments"] = string.Concat(Enumerable.Repeat("-- x\n", n / 5)),
            ["run of statements"] = string.Concat(Enumerable.Repeat("DELETE FROM t WHERE a = 1; ", n / 27)),
            ["long where"] = "DELETE FROM t WHERE " + string.Concat(Enumerable.Repeat("a = 1 AND ", n / 10)) + "b = 2",
            ["many ctes"] = "WITH " + string.Concat(Enumerable.Repeat("a AS (SELECT 1), ", n / 17)) + "z AS (SELECT 1) SELECT 1",
            ["repeated FROM ("] = "SELECT " + string.Concat(Enumerable.Repeat("FROM (", n / 6)),
            ["keyword in a dotted chain"] = "SELECT * FROM a" + string.Concat(Enumerable.Repeat(".FROM.a", n / 7)),
            ["long table list"] = "SELECT * FROM " + string.Concat(Enumerable.Repeat("t, ", n / 3)),
            ["cte name used many times"] = "WITH a AS (SELECT 1) SELECT * FROM " + string.Concat(Enumerable.Repeat("a, ", n / 3)),
            ["same cte name many times"] = "WITH " + string.Concat(Enumerable.Repeat("a AS (SELECT 1), ", n / 17)) + "b AS (SELECT 1) SELECT * FROM a, a, a",
            ["many closing parentheses after cte"] = "WITH a AS (" + string.Concat(Enumerable.Repeat("SELECT (", n / 9)) + new string(')', n / 9),
            ["mongo nesting"] = "db.u.find(" + string.Concat(Enumerable.Repeat("{a:", n / 3)),
            ["mongo brackets"] = "db.u.aggregate(" + new string('[', n),
            ["mongo stage names"] = "db.u.aggregate([" + string.Concat(Enumerable.Repeat("{$lookup: {from: \"x\"}},", n / 23)) + "])",
            ["mongo escapes"] = "db.u.find({a: '" + string.Concat(Enumerable.Repeat("\\u0041", n / 6)),
            ["mongo quotes"] = "db.u.find(" + new string('"', n),
            ["redis quotes"] = "GET " + new string('"', n),
            ["redis words"] = "MGET " + string.Concat(Enumerable.Repeat("a ", n / 2)),
            ["elasticsearch lines"] = "POST /a/_search\n" + string.Concat(Enumerable.Repeat("{}\n", n / 3)),
            ["elasticsearch slashes"] = "GET " + new string('/', n),
        };
        foreach (var (name, input) in inputs)
        {
            // Over the bound: the checks answer at once; and the bound itself, read for real
            foreach (var language in new[] { L.Sql, L.Json, L.Shell, L.Redis, L.Elasticsearch })
            {
                within($"kind {language}: {name}", () => P.StatementKind(language, input));
                within($"readOnly {language}: {name}", () => P.ReadOnlyError(language, input));
                within($"masked {language}: {name}", () => P.MaskedColumnError(Opts(language, o => o.MaskColumns = ["email"]), input));
                within($"objects {language}: {name}", () => P.ObjectsError(Opts(language, o => o.AllowedObjects = ["t"]), input));
            }
            foreach (var d in PolicyHelpers.Dialects) within($"split {d}: {name}", () => P.SplitSqlStatements(input, d));
            var cut = input.Length > N ? input[..N] : input;
            foreach (var language in new[] { L.Sql, L.Json, L.Shell, L.Redis, L.Elasticsearch })
            {
                within($"kind {language} (cut): {name}", () => P.StatementKind(language, cut));
                within($"readOnly {language} (cut): {name}", () => P.ReadOnlyError(language, cut));
                within($"masked {language} (cut): {name}", () => P.MaskedColumnError(Opts(language, o => o.MaskColumns = ["email"]), cut));
                within($"objects {language} (cut): {name}", () => P.ObjectsError(Opts(language, o => o.AllowedObjects = ["t"]), cut));
            }
            foreach (var d in PolicyHelpers.Dialects) within($"split {d} (cut): {name}", () => P.SplitSqlStatements(cut, d));
            foreach (var d in PolicyHelpers.Dialects.Where(d => d != DataExplorerDialect.Sqlite)) within($"estimate {d} (cut): {name}", () => P.WriteEstimateQuery(L.Sql, cut, d));
            within($"estimate mongo (cut): {name}", () => P.WriteEstimateQuery(L.Json, cut));
        }
    }
}

/// <summary>The hostile inputs of <see cref="DataExplorerPolicyTimingTests.HostileInputsOfTwoHundredThousandCharacters"/> at a few thousand characters: the same shapes and checks, in the normal run.</summary>
public class DataExplorerPolicyHostileSmallTests
{
    [Fact]
    public void HostileInputsOfTwoThousandCharacters()
    {
        HostileInputCases.Run(2_000, (label, call) =>
        {
            var ms = PolicyHelpers.Time(call);
            Assert.True(ms < TimingGate.HangGuardMs, $"{label} took {ms:F0} ms");
        });
    }
}

/// <summary>Scale and timing by purpose: inputs of 100,000 to 200,000 characters and ratios of timings. Heavy: run by <c>--filter Category=Heavy</c>, not on every pull request.</summary>
[Trait("Category", "Heavy")]
[Collection(DataExplorerTimingCollection.Name)]
public class DataExplorerPolicyTimingTests(ITestOutputHelper output)
{
    private const int N = PolicyHelpers.N;
    /// <summary>
    /// A hang guard, not a speed bound: a check that takes this long is stuck, however slow the machine is. How fast a check grows
    /// with the text is asserted by <see cref="PolicyCostGrowsLinearly"/> (time at n against time at 2n, with a floor), which a
    /// busy machine cannot upset the way an absolute bound of a second was.
    /// </summary>
    private static double LimitMs => TimingGate.HangGuardMs;

    private static DataExplorerProviderOptions Opts(DataExplorerLanguage language = L.Sql, Action<DataExplorerProviderOptions>? configure = null) => PolicyHelpers.Opts(language, configure);

    private static string Repeat(string unit, int length = N) => PolicyHelpers.Repeat(unit, length);

    /// <summary>Every call of the policy on one SQL text.</summary>
    private static List<(string Name, Action Call)> SqlCalls(string input)
    {
        var calls = new List<(string, Action)>
        {
            ("ReadOnlyError", () => P.ReadOnlyError(L.Sql, input)),
            ("ReadOnlyError mssql", () => P.ReadOnlyError(L.Sql, input, DataExplorerDialect.Mssql)),
            ("OutsideAccessError", () => P.OutsideAccessError(L.Sql, input)),
            ("OutsideAccessError mssql", () => P.OutsideAccessError(L.Sql, input, DataExplorerDialect.Mssql)),
            ("QueryTextFunctionError", () => P.QueryTextFunctionError(L.Sql, input)),
            ("ObjectsError", () => P.ObjectsError(Opts(L.Sql, o => o.AllowedObjects = ["public.*", "orders"]), input)),
            ("MaskedColumnError mask", () => P.MaskedColumnError(Opts(L.Sql, o => o.MaskColumns = ["email", "*.ssn"]), input)),
            ("MaskedColumnError drop, restricted, writable", () => P.MaskedColumnError(Opts(L.Sql, o => { o.DropColumns = ["email"]; o.AllowedObjects = ["orders"]; o.ReadOnly = false; }), input)),
            ("MaskedResultError", () => P.MaskedResultError(Opts(L.Sql, o => o.MaskColumns = ["email", "*.ssn"]), input, ["a"])),
            ("StatementKind", () => P.StatementKind(L.Sql, input)),
            ("QueryObjects", () => P.QueryObjects(L.Sql, input)),
            ("SqlObjects", () => P.SqlObjects(input)),
        };
        foreach (var d in PolicyHelpers.Dialects) calls.Add(($"SplitSqlStatements {d}", () => P.SplitSqlStatements(input, d)));
        foreach (var d in PolicyHelpers.Dialects.Where(d => d != DataExplorerDialect.Sqlite)) calls.Add(($"WriteEstimateQuery {d}", () => P.WriteEstimateQuery(L.Sql, input, d)));
        return calls;
    }

    private void Within(string label, Action call)
    {
        var ms = PolicyHelpers.Time(call);
        if (ms > 250) output.WriteLine($"{label}: {ms:F0} ms");
        Assert.True(ms < LimitMs, $"{label} took {ms:F0} ms");
    }

    /// <summary>The linearity of one check at the bound, asserted.</summary>
    private void AssertLinear(string label, Func<int, Action> at)
    {
        var (linear, quarter, whole) = PolicyHelpers.CheckLinear(at, N);
        if (whole > 250) output.WriteLine($"{label}: {quarter:F0} ms at {N / 4}, {whole:F0} ms at {N}");
        Assert.True(linear, $"{label} is not linear: {quarter:F0} ms at {N / 4} characters, {whole:F0} ms at {N}");
    }

    private static long sink;

    [TimingFact]
    public void TheLinearityCheckTellsALinearFunctionFromAQuadraticOne()
    {
        // The same cost per step in both; the quadratic one takes about a second at the whole size (16,000), well over the 450 ms below which the check
        // lets a function pass, and its quarter 16 times less
        Func<int, Action> linear = n => () => { long x = 0; for (long i = 0; i < n * 5000L; i++) x += i ^ (x >> 3); sink = x; };
        Func<int, Action> quadratic = n => () => { long x = 0; for (long i = 0; i < (long)n * n * 4; i++) x += i ^ (x >> 3); sink = x; };
        var lin = PolicyHelpers.CheckLinear(linear, 16_000);
        var quad = PolicyHelpers.CheckLinear(quadratic, 16_000);
        output.WriteLine($"linear: {lin.Quarter:F0} -> {lin.Whole:F0} ms; quadratic: {quad.Quarter:F0} -> {quad.Whole:F0} ms");
        Assert.True(lin.Linear, $"a linear function was called quadratic: {lin.Quarter:F0} -> {lin.Whole:F0} ms");
        Assert.False(quad.Linear, $"a quadratic function passed: {quad.Quarter:F0} -> {quad.Whole:F0} ms");
    }

    [TimingTheory]
    [InlineData("WHERE ")]
    [InlineData("(a = 1) AND ")]
    [InlineData("open = 1 AND ")]
    [InlineData("a = ') ' AND ")]
    [InlineData("\U0001F600")]
    [InlineData("END\n")]
    public void PolicyCostGrowsLinearly(string unit)
    {
        const string prefix = "UPDATE t SET a=1 WHERE ";
        foreach (var delete in new[] { false, true })
        {
            var head = delete ? "DELETE FROM t WHERE " : prefix;
            foreach (var (name, _) in SqlCalls(head))
            {
                AssertLinear($"{(delete ? "delete" : "update")} {name}: {unit}", n =>
                {
                    // Whole units only: a cut inside a unit such as `(a = 1` leaves the parentheses open, which refuses the write estimate after one cheap pass
                    // where a cut between units verifies it in full: two sizes would then take different paths and the ratio would read as a step in the cost
                    var input = head + string.Concat(Enumerable.Repeat(unit, Math.Max(1, (n - head.Length) / unit.Length)));
                    return SqlCalls(input).First(c => c.Name == name).Call;
                });
            }
        }
    }

    /// <summary>
    /// The case that stayed above its second on a loaded machine: <c>WriteEstimateQuery</c> at 25k and 100k characters, for every
    /// dialect and the texts of the timing tables. The timings go to the test output; the assertion is the same linearity.
    /// </summary>
    [TimingTheory]
    [InlineData("AS t(a, b) ", "")]
    [InlineData("AS t(a, b) ", "SELECT 1 ")]
    [InlineData("(a = 1) AND ", "")]
    [InlineData("WHERE ", "")]
    [InlineData("x = 1 AND ", "")]
    [InlineData("a = ') ' AND ", "")]
    [InlineData("\U0001F600", "")]
    [InlineData("END\n", "")]
    [InlineData("(", "")]
    [InlineData("/* ", "")]
    public void WriteEstimateQueryCostGrowsLinearly(string unit, string prefix)
    {
        foreach (var d in PolicyHelpers.Dialects.Where(d => d != DataExplorerDialect.Sqlite))
        {
            var (linear, quarter, whole) = PolicyHelpers.CheckLinear(n =>
            {
                // Whole units only: a cut in the middle of a unit can leave the parentheses open, which ends the estimate early and would
                // make the two lengths do different work
                var text = "DELETE FROM t WHERE " + prefix + string.Concat(Enumerable.Repeat(unit, Math.Max(1, (n - 20 - prefix.Length) / unit.Length)));
                return () => P.WriteEstimateQuery(L.Sql, text, d);
            }, N);
            if (whole > 100) output.WriteLine($"WriteEstimateQuery {d} {prefix}{unit}: {quarter:F0} ms at {N / 4}, {whole:F0} ms at {N}");
            Assert.True(linear, $"WriteEstimateQuery {d} is not linear for {prefix}{unit}: {quarter:F0} ms at {N / 4}, {whole:F0} ms at {N}");
        }
    }

    /// <summary>
    /// The inputs of <see cref="PolicyCostGrowsLinearly"/> at the bound, run to completion with the hang guard and no ratio: what CI runs
    /// where the growth tests are skipped.
    /// </summary>
    [Theory]
    [InlineData("WHERE ")]
    [InlineData("(a = 1) AND ")]
    [InlineData("open = 1 AND ")]
    [InlineData("a = ') ' AND ")]
    [InlineData("\U0001F600")]
    [InlineData("END\n")]
    public void PolicyCompletesAtTheBound(string unit)
    {
        foreach (var head in new[] { "UPDATE t SET a=1 WHERE ", "DELETE FROM t WHERE " })
        {
            var input = head + string.Concat(Enumerable.Repeat(unit, Math.Max(1, (N - head.Length) / unit.Length)));
            foreach (var (name, call) in SqlCalls(input)) Within($"{head.Split(' ')[0]} {name}: {unit}", call);
        }
    }

    /// <summary>The texts of <see cref="WriteEstimateQueryCostGrowsLinearly"/> at the bound, run to completion with the hang guard and no ratio.</summary>
    [Theory]
    [InlineData("AS t(a, b) ", "")]
    [InlineData("AS t(a, b) ", "SELECT 1 ")]
    [InlineData("(a = 1) AND ", "")]
    [InlineData("WHERE ", "")]
    [InlineData("x = 1 AND ", "")]
    [InlineData("a = ') ' AND ", "")]
    [InlineData("\U0001F600", "")]
    [InlineData("END\n", "")]
    [InlineData("(", "")]
    [InlineData("/* ", "")]
    public void WriteEstimateQueryCompletesAtTheBound(string unit, string prefix)
    {
        foreach (var d in PolicyHelpers.Dialects.Where(d => d != DataExplorerDialect.Sqlite))
        {
            var text = "DELETE FROM t WHERE " + prefix + string.Concat(Enumerable.Repeat(unit, Math.Max(1, (N - 20 - prefix.Length) / unit.Length)));
            Within($"WriteEstimateQuery {d}: {prefix}{unit}", () => P.WriteEstimateQuery(L.Sql, text, d));
        }
    }

    // The words of the reviews' timing tables, the structural shapes of the sweeps, and what the later rounds read
    public static IEnumerable<object[]> Units()
    {
        string[] units =
        [
            "EXEC ", "EXECUTE ", "EXEC /*!", "EXEC --", "EXECUTE/*!*/ /*!", "/*!", "IF ", "WHILE ", "DECLARE ", "BEGIN ", "BEGIN TRAN ", "DO ", "CALL ",
            "PREPARE ", "CREATE FUNCTION ", "CREATE OR REPLACE ", "USE ", "SHUTDOWN ", "WAITFOR ", "DBCC SHOW_STATISTICS ", "INTO OUTFILE ", "INTO ", "DELETE ",
            "DELETE FROM ", "DELETE TOP (", "INSERT INTO ", "TRUNCATE ", "GRANT SELECT ON ", "LOCK ", "COPY ", "DROP TABLE ", "DROP TABLE a, ", "DROP INDEX i ON ",
            "RENAME TABLE a TO b, ", "COMMENT ON COLUMN ", "SHOW COLUMNS IN ", "UPDATE ", "WITH ", "SELECT ", "ON ", "ON\n", "END\n", "END.", "END, ",
            "dm_exec_sql_text/**/(", "dblink_exec -- c\n(", "pg_sleep /* c */ (", "SLEEP (", "(", "[", "{", ")", "a.", "a..", "\"a\".", "a AS (SELECT 1), ",
            "a(x) AS (SELECT 1), ", "U&\"a\" ", "\r", "$a$ ", "'", "\"", "`", "/* /* ", "*/ ", "/*!50000 ", "BEGIN SELECT 1; ", "IF 1=1 BEGIN ",
            "WHERE a IN (SELECT 1) AND ", "FROM (", "FROM a)", "UPDATE a, ", "TRUNCATE a, ", "LOCK a, ", "EXEC @a ", "N'", "SELECT a INTO b ", "REFERENCES a ",
            "FROM (SELECT * ", "WITH x(a) AS (", "SELECT * UNION ", "a * ", "FOR XML ", "FOR SYSTEM_TIME ", "JOIN a USING (", "STRAIGHT_JOIN a ", "CROSS APPLY a ",
            "FROM (a, ", "FROM ((((", "EXISTS (SELECT * ", "TABLE a UNION ", "WINDOW w AS (", "USE INDEX (", "AS t(a, b) ", "SELECT [use], ", "x CASCADE ",
            "e", "\U0001F600", "\U0001F600a", "a\U0001F600", ";", "/**/", "-- x\n", "a(", "a,", "SELECT 1; ", "pg_sleep(", "EXEC sp_executesql ", "EXEC xp_cmdshell ",
        ];
        foreach (var unit in units)
        {
            yield return [unit, string.Empty];
            yield return [unit, "SELECT 1 "];
        }
    }

    [Theory]
    [MemberData(nameof(Units))]
    public void EverySqlShapeAtTheBoundIsReadInLinearTime(string unit, string prefix)
    {
        var input = (prefix + Repeat(unit)).Substring(0, N);
        Assert.Equal(N, input.Length);
        foreach (var (name, call) in SqlCalls(input)) Within($"{name}: {prefix}{unit}", call);
    }

    [Theory]
    [InlineData("\U0001F600")]
    [InlineData("END\n")]
    [InlineData("END.")]
    [InlineData("END, ")]
    [InlineData("ON\n")]
    [InlineData("IF ")]
    [InlineData("WHERE ")]
    [InlineData("(a = 1) AND ")]
    [InlineData("open = 1 AND ")]
    [InlineData("a = ') ' AND ")]
    public void TheWriteEstimateAndTheKindOfAConditionMadeOfTheWords(string unit)
    {
        const string prefix = "UPDATE t SET a=1 WHERE ";
        var input = prefix + Repeat(unit, N - prefix.Length);
        Assert.Equal(N, input.Length);
        foreach (var (name, call) in SqlCalls(input)) Within(name, call);
        var del = "DELETE FROM t WHERE " + Repeat(unit, N - 20);
        foreach (var (name, call) in SqlCalls(del)) Within($"delete: {name}", call);
    }

    [Fact]
    public void ARunOfEmojiIsOneTokenPerEmoji()
    {
        var emoji = string.Concat(Enumerable.Repeat("\U0001F600", N / 2));
        Assert.Equal(N, emoji.Length);
        foreach (var reading in P.SqlReadings) Within("tokenize", () => P.TokenizeSql(emoji, reading));
        var tokens = P.TokenizeSql("SELECT \U0001F600\U0001F600 FROM t");
        Assert.Equal(["SELECT", "\U0001F600", "\U0001F600", "FROM", "t"], tokens.Select(t => t.Raw));
    }

    [Fact]
    public void StarsInAFieldInEveryPlaceARequestNamesOneOnASourceWithMasks()
    {
        var stars = new string('*', N - 60);
        var sources = new[] { Opts(L.Elasticsearch, o => o.MaskColumns = ["email", "*.ssn", "c*c*c*c*c*x"]), Opts(L.Elasticsearch, o => o.DropColumns = ["email"]) };
        var requests = new[]
        {
            $"GET /orders/_search?sort={stars}z", $"GET /orders/_search?fields={stars}z", $"GET /orders/_search?docvalue_fields={stars}z", $"GET /orders/_search?stored_fields={stars}z",
            $"GET /orders/_search?_source={stars}z", $"GET /orders/_search?q={stars}z:x", $"GET /orders/_search?q={stars}z&df={stars}",
            $"POST /orders/_search\n{{\"sort\":[\"{stars}z\"]}}", $"POST /orders/_search\n{{\"sort\":[{{\"{stars}z\":\"asc\"}}]}}", $"POST /orders/_search\n{{\"fields\":[\"{stars}z\"]}}",
            $"POST /orders/_search\n{{\"docvalue_fields\":[\"{stars}z\"]}}", $"POST /orders/_search\n{{\"aggs\":{{\"a\":{{\"terms\":{{\"field\":\"{stars}z\"}}}}}}}}",
            $"POST /orders/_search\n{{\"aggs\":{{\"{stars}z\":{{\"terms\":{{\"field\":\"a\"}}}}}}}}", $"POST /orders/_search\n{{\"highlight\":{{\"fields\":{{\"{stars}z\":{{}}}}}}}}",
            $"POST /orders/_search\n{{\"_source\":{{\"includes\":[\"{stars}z\"]}}}}", $"POST /orders/_search\n{{\"query\":{{\"multi_match\":{{\"query\":\"x\",\"fields\":[\"{stars}z\"]}}}}}}",
        };
        foreach (var source in sources)
        {
            foreach (var request in requests)
            {
                var input = request.Length > N ? request[..N] : request;
                Within("MaskedColumnError " + input[..60], () => P.MaskedColumnError(source, input));
                Within("ReadOnlyError " + input[..60], () => P.ReadOnlyError(L.Elasticsearch, input));
                Within("ObjectsError " + input[..60], () => P.ObjectsError(Opts(L.Elasticsearch, o => { o.MaskColumns = source.MaskColumns; o.DropColumns = source.DropColumns; o.AllowedObjects = ["orders"]; }), input));
            }
        }
    }

    [Fact]
    public void TheMatcherTakesTheStarRunsARegularExpressionMadeExponentialInLinearTime()
    {
        var text = new string('a', N);
        Within("wildcard", () => Assert.False(Qodalis.Server.Services.DataExplorerPolicyParts.Patterns.WildcardMatch("*a*a*a*a*a*a*a*a*a*b", text)));
        Assert.True(Qodalis.Server.Services.DataExplorerPolicyParts.Patterns.WildcardMatch("*a*a*a*a*a*a*a*a*a*", text));
        Within("MatchesAny", () => Assert.False(P.MatchesAny(new string('c', N) + "z", ["c*c*c*c*c*c*c*c*x", "email"])));
        Within("IsObjectAllowed sql", () => P.IsObjectAllowed(text, ["*a*a*a*a*a*a*b"], L.Sql));
        Within("IsObjectAllowed redis", () => P.IsObjectAllowed(text, ["*a*a*a*a*a*a*b"], L.Redis));
        Assert.True(P.MatchesAny("Users", ["u*"]));
        Assert.False(P.MatchesAny("orders", ["u*"]));
        Assert.True(P.MatchesAny("a.b", ["a.*"]));
        Assert.True(P.MatchesAny("anything", ["*"]));
        Assert.False(P.MatchesAny("anything", []));
        Assert.True(P.MatchesAny("a\nb", ["a*b"]));
    }

    [Fact]
    public void DottedRunsInMongoElasticsearchAndScriptsOnSourcesWithMasksAndDrops()
    {
        var dotted = Repeat("a.", N - 80);
        var masks = new[] { Opts(L.Json, o => o.MaskColumns = ["email", "*.ssn"]), Opts(L.Shell, o => o.DropColumns = ["email", "x.*.y"]) };
        foreach (var source in masks)
        {
            foreach (var input in new[]
            {
                $"db.orders.distinct('{dotted}a')", $"db.orders.aggregate([{{$project: {{x: '${dotted}a'}}}}])", $"db.orders.aggregate([{{$group: {{_id: null, '{dotted}a': {{$sum: 1}}}}}}])",
                $"db.orders.find({{}}).sort({{'{dotted}a': 1}})", $"db.orders.aggregate([{{$lookup: {{from: 'c', localField: '{dotted}a', foreignField: 'x', as: 'y'}}}}])",
            })
            {
                Within(input[..40], () => P.MaskedColumnError(source, input));
            }
        }
        var es = Opts(L.Elasticsearch, o => o.MaskColumns = ["email", "*.ssn"]);
        foreach (var input in new[]
        {
            $"GET /orders/_search?sort={dotted}a", $"GET /orders/_search?q={dotted}a:x", $"POST /orders/_search\n{{\"fields\":[\"{dotted}a\"]}}",
            $"POST /orders/_search\n{{\"script_fields\":{{\"x\":{{\"script\":\"doc['{dotted}a']\"}}}}}}", $"POST /orders/_search\n{{\"query\":{{\"script\":{{\"script\":{{\"source\":\"{dotted}a\"}}}}}}}}",
        })
        {
            Within(input[..40], () => P.MaskedColumnError(es, input));
        }
    }

    [Fact]
    public void MongoElasticsearchAndRedisOnHostileBodies()
    {
        var documents = new (string Name, string Input, DataExplorerLanguage Language)[]
        {
            ("mongo deep arrays", "db.u.aggregate(" + new string('[', N - 20), L.Json),
            ("mongo many stages", "db.u.aggregate([" + Repeat("{$project: {a: \"$email\"}},", N - 20) + "])", L.Json),
            ("mongo many keys", "db.u.aggregate([{$group: {" + Repeat("a: 1, ", N - 20) + "}}])", L.Json),
            ("es deep object", "POST /a/_search\n" + Repeat("{\"a\":", 80_000) + "1" + new string('}', 4_000), L.Elasticsearch),
            ("es many keys", "POST /a/_search\n{" + Repeat("\"a\":1,", N - 40) + "\"b\":2}", L.Elasticsearch),
            ("es ndjson", "POST /a/_msearch\n" + Repeat("{}\n", N - 20), L.Elasticsearch),
            ("es many parameters", "GET /a/_search?" + Repeat("a=b&", N - 20), L.Elasticsearch),
            ("es many sort items", "GET /a/_search?sort=" + Repeat("x,", N - 30), L.Elasticsearch),
            ("es encoded path", "GET /" + Repeat("%25", N - 30) + "/_search", L.Elasticsearch),
            ("es long index list", "GET /" + Repeat("a,", N - 30) + "/_search", L.Elasticsearch),
            ("es many dots in the path", "GET /" + Repeat("./", N - 30) + "_search", L.Elasticsearch),
            ("redis many words", "MGET " + Repeat("k ", N - 20), L.Redis),
            ("redis many quotes", "GET " + Repeat("\"", N - 20), L.Redis),
            ("redis long pattern", "KEYS " + Repeat("*a", N - 20), L.Redis),
        };
        foreach (var (name, input, language) in documents)
        {
            Within("MaskedColumnError " + name, () => P.MaskedColumnError(Opts(language, o => o.MaskColumns = ["email", "*.ssn"]), input));
            Within("ObjectsError " + name, () => P.ObjectsError(Opts(language, o => o.AllowedObjects = ["a*", "k*"]), input));
            Within("ReadOnlyError " + name, () => P.ReadOnlyError(language, input));
            Within("StatementKind " + name, () => P.StatementKind(language, input));
        }
    }

    [Fact]
    public void HostileInputsOfTwoHundredThousandCharacters() => HostileInputCases.Run(200_000, Within);

    [Fact]
    public void KeywordRunsAreReadInOnePass()
    {
        const int n = 100_000;
        var inputs = new Dictionary<string, string>
        {
            ["the reviewed USING list"] = "DELETE FROM t " + string.Concat(Enumerable.Repeat("USING a ", 12_500)),
            ["USING runs with no name"] = "DELETE FROM t " + string.Concat(Enumerable.Repeat("USING ", 16_000)),
            ["a USING list under a SELECT"] = "SELECT email FROM t " + string.Concat(Enumerable.Repeat("USING a ", 12_500)),
            ["USING with commas"] = "DELETE FROM t USING " + string.Concat(Enumerable.Repeat("a, ", 30_000)),
            ["USING of parentheses"] = "DELETE FROM t " + string.Concat(Enumerable.Repeat("USING (a) ", 10_000)),
        };
        foreach (var keyword in new[] { "USING", "JOIN", "FROM", "ON", "WITH", "AS", "UNION", "VALUES", "LATERAL" })
        {
            inputs[$"{keyword} alone"] = string.Concat(Enumerable.Repeat($"{keyword} ", n / (keyword.Length + 1)));
            inputs[$"{keyword} with a name"] = string.Concat(Enumerable.Repeat($"{keyword} a ", n / (keyword.Length + 3)));
            if (keyword is "USING" or "FROM" or "AS") inputs[$"{keyword} with parentheses"] = string.Concat(Enumerable.Repeat($"{keyword} (a) ", n / (keyword.Length + 5)));
        }
        foreach (var (name, input) in inputs)
        {
            foreach (var (label, call) in SqlCalls(input)) Within($"{label}: {name}", call);
        }
    }

    [Fact]
    public void EveryCheckingFunctionAnswersAtOnceForALongerText()
    {
        var over = "SELECT 1 /* " + new string(' ', N) + " */";
        const string message = "The query is longer than 100,000 characters";
        Assert.Equal(100000, P.MaxQueryLength);
        Assert.Null(P.QueryLengthError(new string('a', 100000)));
        Assert.Equal(message, P.QueryLengthError(new string('a', 100001)));
        Assert.Null(P.QueryLengthError(string.Empty));
        var watch = Stopwatch.StartNew();
        Assert.Equal(message, P.ReadOnlyError(L.Sql, over));
        Assert.Equal(message, P.ReadOnlyError(L.Redis, over));
        Assert.Equal(message, P.ReadOnlyError(L.Elasticsearch, over));
        Assert.Equal(message, P.ReadOnlyError(L.Json, over));
        Assert.Equal(message, P.OutsideAccessError(L.Sql, over));
        Assert.Equal(message, P.QueryTextFunctionError(L.Sql, over));
        Assert.Equal(message, P.ObjectsError(Opts(L.Sql, o => o.AllowedObjects = ["t"]), over));
        Assert.Equal(message, P.MaskedColumnError(Opts(L.Sql, o => o.MaskColumns = ["email"]), over));
        Assert.Equal(message, P.MaskedColumnError(Opts(L.Elasticsearch, o => o.MaskColumns = ["email"]), over));
        Assert.Equal(message, P.MaskedResultError(Opts(L.Sql, o => o.MaskColumns = ["email"]), over, ["a"]));
        Assert.Equal([over], P.SplitSqlStatements(over));
        Assert.Equal([over], P.SplitSqlStatements(over, DataExplorerDialect.Mssql));
        Assert.Equal(DataExplorerStatementKind.OtherWrite, P.StatementKind(L.Sql, over));
        Assert.Equal(DataExplorerStatementKind.OtherWrite, P.StatementKind(L.Redis, over));
        Assert.Null(P.WriteEstimateQuery(L.Sql, "DELETE FROM t WHERE " + new string(' ', N)));
        Assert.Null(P.QueryObjects(L.Sql, over));
        Assert.True(watch.ElapsedMilliseconds < TimingGate.HangGuardMs, "the length checks answer at once (hang guard)");

        // A text of exactly the bound is still read
        var q = "SELECT 1" + new string(' ', N - 8);
        Assert.Equal(N, q.Length);
        Assert.Null(P.ReadOnlyError(L.Sql, q));
        Assert.Equal(["SELECT 1"], P.SplitSqlStatements(q));
        Assert.Equal(DataExplorerStatementKind.Read, P.StatementKind(L.Sql, q));
    }

    [Fact]
    public void NoRegularExpressionIsBuiltFromRequestText()
    {
        // The policy sources hold exactly the regular expressions made once from constants: the three error message matchers
        // (linear: NonBacktracking) and the glob cache kept for callers (built from a configured pattern, never from a request)
        var folder = FindPolicyFolder();
        if (folder is null)
        {
            output.WriteLine("the sources are not reachable from here: skipped");
            return;
        }
        var uses = new List<string>();
        foreach (var file in Directory.GetFiles(folder, "*.cs", SearchOption.AllDirectories).Concat([Path.Combine(Path.GetDirectoryName(folder)!, "DataExplorerPolicy.cs")]))
        {
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i].TrimStart();
                if (line.StartsWith("//") || line.StartsWith("///") || line.StartsWith("*") || line.StartsWith("/*")) continue;
                if (line.Contains("new Regex(") || line.Contains("static readonly Regex ") || line.Contains("Regex.Match") || line.Contains("Regex.IsMatch") || line.Contains("Regex.Replace") || line.Contains("[GeneratedRegex") || line.Contains("new System.Text.RegularExpressions.Regex"))
                {
                    uses.Add($"{Path.GetFileName(file)}:{i + 1}");
                }
            }
        }
        // Results.cs: three matchers; DataExplorerPolicy.cs: GlobToRegex; SqlGrammar.cs: the fixed JSON-reader name pattern (never built from request text)
        Assert.True(uses.Count == 5, "regular expressions in the policy: " + string.Join(", ", uses));
        Assert.Equal(3, uses.Count(u => u.StartsWith("Results.cs", StringComparison.Ordinal)));
        Assert.Single(uses, u => u.StartsWith("DataExplorerPolicy.cs", StringComparison.Ordinal));
        Assert.Single(uses, u => u.StartsWith("SqlGrammar.cs", StringComparison.Ordinal));
        var results = File.ReadAllText(Path.Combine(folder, "Results.cs"));
        Assert.Contains("RegexOptions.NonBacktracking", results);
    }

    private static string? FindPolicyFolder()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "src", "Qodalis.Server", "Services", "DataExplorerPolicy");
            if (Directory.Exists(candidate)) return candidate;
        }
        return null;
    }
}
