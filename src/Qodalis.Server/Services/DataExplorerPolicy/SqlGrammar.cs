using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using static Qodalis.Server.Services.DataExplorerPolicyParts.SqlLexer;

namespace Qodalis.Server.Services.DataExplorerPolicyParts;

/*
 * THE RECOGNISER of restricted SQL sources (`AllowedObjects`, or masks and drops in `strict` masking). Port of Node's `sql-grammar.ts`.
 *
 * The rule: a text is accepted only if ALL of it is read by the small positive grammar below. A construct the grammar does not model is not skipped:
 * the text is refused, with the first construct it could not follow and the form that is accepted. The grammar is a recursive-descent parser over
 * the tokens of ONE reading of the text (see `SqlLexer.ReadingsFor`); the caller runs it under every reading of the source's dialect and accepts a text
 * only when every reading accepts it. The parser keeps facts (objects, column mentions, `*` items, bare names, positional references, JSON
 * operators); `SqlRestricted` judges them against the source's rules.
 *
 * Linear: every token is consumed once; the only look-ahead is bounded by MaxDepth. Nesting deeper than MaxDepth is refused (no recursion
 * past it, so no stack overflow).
 */

/// <summary>The dialect a reading of a text is parsed as.</summary>
internal enum SqlGrammarDialect { Postgres, Mssql, Mysql, Sqlite }

/// <summary>A table, view or other relation the text reads or writes (never a CTE of the text).</summary>
internal sealed record ObjectRef(List<Patterns.SqlNamePart> Parts, int At);

/// <summary>A mention of a column by name (a bare name, or the last part of a dotted one).</summary>
internal sealed class Mention
{
    internal required string Name { get; init; }

    /// <summary>Whether it is a plain item of the outermost select (decided when the statement ends).</summary>
    internal bool Plain { get; set; }

    internal int At { get; init; }

    /// <summary>Where it stands ("in WHERE", "in an expression", ...).</summary>
    internal string Clause { get; set; } = string.Empty;

    /// <summary>How it was used when it is no plain item: <c>qualifier</c> (a method or field of it: <c>email.value(...)</c>), <c>field</c> (<c>(x).email</c>), <c>alias</c> (a name that stands as an alias) or <c>column</c>.</summary>
    internal string? Use { get; init; }

    /// <summary>The name written right before it and a dot (<c>u</c> in <c>u.email</c>), and the scope it was written in.</summary>
    internal string? Qual { get; set; }

    internal GrammarScope? Scope { get; set; }
}

/// <summary>A <c>*</c> or <c>alias.*</c>.</summary>
internal sealed class StarFact
{
    internal int At { get; init; }

    /// <summary>A complete plain item of the outermost select (decided when the statement ends).</summary>
    internal bool Plain { get; set; }

    /// <summary>Allowed anywhere: <c>COUNT(*)</c>, or the select list directly inside <c>EXISTS (...)</c>.</summary>
    internal bool Exempt { get; set; }

    internal required string Text { get; init; }
}

/// <summary>A bare name used as a value: a column, or (when it names a table or alias of the scope) a whole row.</summary>
internal sealed record BareRef(string Name, int At, GrammarScope Scope);

/// <summary><c>ORDER BY 2</c>, <c>GROUP BY 2</c>.</summary>
internal sealed record Positional(string Kind, double? N, int At, SelectInfo? Select);

internal enum SelectItemKind { Star, Column, Other }

internal sealed record SelectItemInfo(SelectItemKind Kind, Mention? Mention = null);

internal sealed class SelectInfo
{
    internal List<SelectItemInfo> Items { get; } = [];
}

internal sealed class GrammarScope(GrammarScope? parent = null)
{
    internal HashSet<string> Rows { get; } = new(StringComparer.Ordinal);

    internal GrammarScope? Parent { get; } = parent;

    internal bool Has(string name)
    {
        for (var s = this; s is not null; s = s.Parent) if (s.Rows.Contains(name)) return true;
        return false;
    }
}

internal sealed record JsonFact(int At, string What);

/// <summary>What the parser kept of a text it read completely.</summary>
internal sealed class Recognition
{
    internal List<ObjectRef> Objects { get; init; } = [];
    internal List<Mention> Mentions { get; init; } = [];
    internal List<StarFact> Stars { get; init; } = [];
    internal List<BareRef> BareRefs { get; init; } = [];

    /// <summary>Names written before a dot (a table, alias or schema; a masked column used as a qualifier when it names none of the scope).</summary>
    internal List<BareRef> Qualifiers { get; init; } = [];

    /// <summary>The indices of <c>NATURAL</c> joins.</summary>
    internal List<int> Naturals { get; init; } = [];

    /// <summary>The indices of the column lists of CTEs (<c>WITH x(a, b) AS</c>): they rename columns.</summary>
    internal List<int> AliasLists { get; init; } = [];

    internal List<Positional> Positionals { get; init; } = [];
    internal List<JsonFact> Json { get; init; } = [];

    /// <summary>The text writes (INSERT, UPDATE, DELETE).</summary>
    internal bool Write { get; init; }

    /// <summary>Whether a set operation stands at the top level of the statement.</summary>
    internal bool SetOperation { get; init; }
}

/// <summary>What the recogniser made of a text: it read all of it (<see cref="Recognition"/>), or it did not (<see cref="Error"/>).</summary>
internal sealed class GrammarResult
{
    internal Recognition? Recognition { get; init; }

    /// <summary>The refusal, as a sentence (names the construct and the accepted form).</summary>
    internal string? Error { get; init; }

    /// <summary>The statement does not start with a word this grammar models: the caller may fall back.</summary>
    internal bool Unmodelled { get; init; }

    internal bool Ok => Recognition is not null;
}

internal static class SqlGrammar
{
    internal const int MaxDepth = 64;

    /// <summary>
    /// The productions of the recogniser that recurse, each through <c>Enter()</c> (one counter, <see cref="MaxDepth"/>): the entry of every expression (<c>ExprCore</c>, which <c>BETWEEN</c> re-enters),
    /// expression lists, subqueries, FROM items, <c>CASE</c>, <c>EXISTS</c>, call arguments, window specifications, parentheses, <c>ARRAY[...]</c>, subscripts, <c>AT TIME ZONE</c> and <c>INTERVAL</c> operands, <c>TOP (...)</c>.
    /// </summary>
    internal static readonly string[] RecursiveProductions = ["ExprCore", "ExprList", "QuerySub", "FromItem", "CaseExpression", "CallArgs", "WindowSpec", "PrimaryPunct", "PrimaryWord", "Postfix"];

    /// <summary>A name with more parts than this (server.database.schema.table) is refused.</summary>
    internal const int MaxNamePartsFollowed = 3;

    private static HashSet<string> Set(params string[] words) => new(words, StringComparer.Ordinal);

    // ── Words ────────────────────────────────────────────────────────

    /// <summary>Structural words: never an unquoted alias, name or operand (unless the dialect lists them in <see cref="BareAliasOk"/>).</summary>
    internal static readonly HashSet<string> Structural = Set(
        "SELECT", "FROM", "WHERE", "GROUP", "ORDER", "HAVING", "LIMIT", "OFFSET", "FETCH", "FOR", "UNION", "INTERSECT", "EXCEPT", "MINUS", "JOIN", "INNER",
        "LEFT", "RIGHT", "FULL", "CROSS", "NATURAL", "ON", "USING", "WINDOW", "QUALIFY", "RETURNING", "INTO", "WITH", "VALUES", "SET", "AS", "AND", "OR", "NOT",
        "IS", "IN", "LIKE", "ILIKE", "BETWEEN", "CASE", "WHEN", "THEN", "ELSE", "END", "ESCAPE", "COLLATE", "OVER", "FILTER", "WITHIN", "OUTER", "APPLY", "PIVOT",
        "UNPIVOT", "OPTION", "TABLESAMPLE", "LATERAL", "STRAIGHT_JOIN", "DISTINCT", "ALL", "ANY", "SOME", "EXISTS", "ASC", "DESC", "XOR", "ONLY", "TABLE", "DEFAULT");

    /// <summary>The reserved words of SQL Server (Microsoft list): the only structural words there (the others are names: <c>SELECT 1 limit</c>).</summary>
    internal static readonly HashSet<string> TsqlReserved = Set(
        "ADD", "ALL", "ALTER", "AND", "ANY", "AS", "ASC", "AUTHORIZATION", "BACKUP", "BEGIN", "BETWEEN", "BREAK", "BROWSE", "BULK", "BY", "CASCADE",
        "CASE", "CHECK", "CHECKPOINT", "CLOSE", "CLUSTERED", "COALESCE", "COLLATE", "COLUMN", "COMMIT", "COMPUTE", "CONSTRAINT", "CONTAINS",
        "CONTAINSTABLE", "CONTINUE", "CONVERT", "CREATE", "CROSS", "CURRENT", "CURRENT_DATE", "CURRENT_TIME", "CURRENT_TIMESTAMP", "CURRENT_USER",
        "CURSOR", "DATABASE", "DBCC", "DEALLOCATE", "DECLARE", "DEFAULT", "DELETE", "DENY", "DESC", "DISTINCT", "DISTRIBUTED", "DOUBLE", "DROP",
        "ELSE", "END", "ERRLVL", "ESCAPE", "EXCEPT", "EXEC", "EXECUTE", "EXISTS", "EXIT", "EXTERNAL", "FETCH", "FILE", "FILLFACTOR", "FOR", "FOREIGN",
        "FREETEXT", "FREETEXTTABLE", "FROM", "FULL", "FUNCTION", "GOTO", "GRANT", "GROUP", "HAVING", "HOLDLOCK", "IDENTITY", "IDENTITY_INSERT",
        "IDENTITYCOL", "IF", "IN", "INDEX", "INNER", "INSERT", "INTERSECT", "INTO", "IS", "JOIN", "KEY", "KILL", "LEFT", "LIKE", "LINENO", "MERGE",
        "NATIONAL", "NOCHECK", "NONCLUSTERED", "NOT", "NULL", "NULLIF", "OF", "OFF", "OFFSETS", "ON", "OPEN", "OPENDATASOURCE", "OPENQUERY",
        "OPENROWSET", "OPENXML", "OPTION", "OR", "ORDER", "OUTER", "OVER", "PERCENT", "PIVOT", "PLAN", "PRECISION", "PRIMARY", "PRINT", "PROC",
        "PROCEDURE", "PUBLIC", "RAISERROR", "READ", "READTEXT", "RECONFIGURE", "REFERENCES", "REPLICATION", "RESTORE", "RESTRICT", "RETURN",
        "REVERT", "REVOKE", "RIGHT", "ROLLBACK", "ROWCOUNT", "ROWGUIDCOL", "RULE", "SAVE", "SCHEMA", "SECURITYAUDIT", "SELECT", "SESSION_USER",
        "SET", "SETUSER", "SHUTDOWN", "SOME", "STATISTICS", "SYSTEM_USER", "TABLE", "TABLESAMPLE", "TEXTSIZE", "THEN", "TO", "TOP", "TRAN",
        "TRANSACTION", "TRIGGER", "TRUNCATE", "TRY_CONVERT", "TSEQUAL", "UNION", "UNIQUE", "UNPIVOT", "UPDATE", "UPDATETEXT", "USE", "USER",
        "VALUES", "VARYING", "VIEW", "WAITFOR", "WHEN", "WHERE", "WHILE", "WITH", "WRITETEXT");

    /// <summary>
    /// The structural words a dialect takes as a BARE table or item alias (live: PostgreSQL 17, MySQL 8.4, SQLite 3, SQL Server 2019 on Azure SQL Edge,
    /// <c>SELECT 1 FROM t &lt;word&gt;</c>): the others are reserved there.
    /// </summary>
    internal static readonly Dictionary<SqlGrammarDialect, HashSet<string>> BareAliasOk = new()
    {
        [SqlGrammarDialect.Postgres] = Set("SET", "VALUES", "OPTION", "QUALIFY"),
        [SqlGrammarDialect.Mysql] = Set("FULL", "OFFSET", "RETURNING"),
        [SqlGrammarDialect.Sqlite] = Set("OFFSET", "WINDOW", "FETCH", "FOR", "TABLESAMPLE", "WITH", "QUALIFY", "OPTION"),
        [SqlGrammarDialect.Mssql] = Set(),
    };

    /// <summary>What an unquoted word may be where a value stands although it is structural: constants of the SQL standard.</summary>
    internal static readonly HashSet<string> ConstantWords = Set(
        "NULL", "TRUE", "FALSE", "UNKNOWN", "CURRENT_DATE", "CURRENT_TIME", "CURRENT_TIMESTAMP", "LOCALTIME", "LOCALTIMESTAMP", "CURRENT_USER", "SESSION_USER",
        "USER", "SYSTEM_USER", "CURRENT_CATALOG", "CURRENT_SCHEMA", "CURRENT_ROLE", "DEFAULT");

    /// <summary>SQL Server table hints, the only ones read: <c>WITH (hint, ...)</c>, or one of them alone in parentheses (live: <c>(NOLOCK)</c> works, <c>(NOLOCK, ROWLOCK)</c> does not). In the order of the list.</summary>
    internal static readonly string[] TsqlTableHintList =
    [
        "NOLOCK", "READUNCOMMITTED", "READCOMMITTED", "READCOMMITTEDLOCK", "REPEATABLEREAD", "SERIALIZABLE", "HOLDLOCK", "UPDLOCK", "XLOCK", "TABLOCK",
        "TABLOCKX", "PAGLOCK", "ROWLOCK", "NOWAIT", "READPAST", "SNAPSHOT", "NOEXPAND", "FORCESEEK", "FORCESCAN", "KEEPIDENTITY", "KEEPDEFAULTS", "IGNORE_CONSTRAINTS",
        "IGNORE_TRIGGERS",
    ];

    internal static readonly HashSet<string> TsqlTableHints = new(TsqlTableHintList, StringComparer.Ordinal);

    /// <summary>
    /// The words of <see cref="ConstantWords"/> (and the neighbours that look like them) that a COLUMN may be named, per dialect, verified live on 2026-12-27
    /// (PostgreSQL 17, MySQL 8.4, SQLite 3, SQL Server 2019 on Azure SQL Edge): <c>CREATE TABLE t ("word" text)</c> then <c>SELECT word FROM t</c> unquoted returns the
    /// column. Where the engine reads such a word as a column, the grammar reads it as one too (a mention a mask rule applies to). The other constants stay constants.
    /// </summary>
    internal static readonly Dictionary<SqlGrammarDialect, HashSet<string>> ColumnWords = new()
    {
        [SqlGrammarDialect.Postgres] = Set("UNKNOWN", "VALUE", "VALUES", "CURRENT", "ROW"),
        [SqlGrammarDialect.Mysql] = Set("USER", "SESSION_USER", "SYSTEM_USER", "CURRENT_ROLE", "CURRENT_CATALOG", "CURRENT_SCHEMA", "UNKNOWN", "VALUE", "CURRENT"),
        [SqlGrammarDialect.Mssql] = Set("CURRENT_ROLE", "CURRENT_CATALOG", "UNKNOWN", "TRUE", "FALSE", "LOCALTIME", "LOCALTIMESTAMP", "VALUE", "ROW"),
        [SqlGrammarDialect.Sqlite] = Set("USER", "CURRENT_USER", "SESSION_USER", "SYSTEM_USER", "CURRENT_ROLE", "CURRENT_CATALOG", "CURRENT_SCHEMA", "UNKNOWN", "TRUE", "FALSE", "LOCALTIME", "LOCALTIMESTAMP", "VALUE", "CURRENT", "ROW"),
    };

    /// <summary>The typed-literal words MySQL has (<c>date '2020-01-01'</c>): PostgreSQL has every one of <see cref="TypedLiteralWords"/>; SQL Server and SQLite none (there <c>date 'x'</c> is the column <c>date</c> with the alias <c>'x'</c>).</summary>
    internal static readonly HashSet<string> MysqlTypedLiterals = Set("DATE", "TIME", "TIMESTAMP");

    /// <summary>PostgreSQL's prefix operators beyond <see cref="PrefixOperators"/>: <c>@</c> (absolute value; <c>@@</c> is two of them): <c>@id</c> is an operator and the column <c>id</c>, no parameter.</summary>
    internal static readonly HashSet<string> PgPrefixOperators = Set("@");

    /// <summary>The query hints of <c>OPTION (...)</c> in SQL Server (one hint, or several joined by commas); <c>#</c> stands for a number.</summary>
    internal static readonly string[][] TsqlQueryHints =
    [
        ["RECOMPILE"], ["MAXDOP", "#"], ["FAST", "#"], ["MAXRECURSION", "#"], ["FORCE", "ORDER"], ["KEEP", "PLAN"], ["KEEPFIXED", "PLAN"], ["EXPAND", "VIEWS"], ["ROBUST", "PLAN"],
        ["HASH", "GROUP"], ["ORDER", "GROUP"], ["HASH", "UNION"], ["MERGE", "UNION"], ["CONCAT", "UNION"], ["HASH", "JOIN"], ["LOOP", "JOIN"], ["MERGE", "JOIN"],
        ["FORCE", "EXTERNALPUSHDOWN"], ["DISABLE", "EXTERNALPUSHDOWN"], ["OPTIMIZE", "FOR", "UNKNOWN"], ["NO_PERFORMANCE_SPOOL"],
    ];

    /// <summary>The message of a text the recogniser failed on for a reason of its own (a bug, a stack limit): the text is refused, never accepted and never answered with a server error.</summary>
    internal const string InternalRefusal = "This source only accepts queries its checks fully understand: the checks could not read this text to the end (an internal limit; make the query shorter or simpler)";

    internal static readonly HashSet<string> Operators = Set(
        "+", "-", "*", "/", "%", "^", "&", "|", "~", "#", "<", ">", "=", "==", "<>", "!=", "<=", ">=", "<=>", "<<", ">>", "||", "->", "->>", "#>", "#>>", "@>", "<@",
        "?", "?|", "?&", "@?", "@@", "~*", "!~", "!~*", "~~", "!~~", "~~*", "!~~*", "&&", "<->", "<#>", "^@", "<<=", ">>=", "&<", "&>", "-|-", "<%", "%>", ":=");

    internal static readonly HashSet<string> JsonOperators = Set("->", "->>", "#>", "#>>", "@>", "<@", "?", "?|", "?&", "@?", "@@");
    internal static readonly HashSet<string> Comparisons = Set("=", "==", "<>", "!=", "<", ">", "<=", ">=", "<=>");
    internal static readonly HashSet<string> PrefixOperators = Set("-", "+", "~", "!");

    internal static readonly HashSet<string> TypedLiteralWords = Set(
        "DATE", "TIME", "TIMESTAMP", "TIMESTAMPTZ", "TIMETZ", "INT", "INTEGER", "BIGINT", "SMALLINT", "TEXT", "VARCHAR", "CHAR", "BOOLEAN", "BOOL", "NUMERIC",
        "DECIMAL", "FLOAT", "REAL", "JSON", "JSONB", "UUID", "BYTEA", "BIT", "XML", "MONEY");

    internal static readonly HashSet<string> IntervalUnits = Set(
        "YEAR", "QUARTER", "MONTH", "WEEK", "DAY", "HOUR", "MINUTE", "SECOND", "MICROSECOND", "MILLISECOND", "YEARS", "MONTHS", "WEEKS", "DAYS", "HOURS", "MINUTES",
        "SECONDS", "YEAR_MONTH", "DAY_HOUR", "DAY_MINUTE", "DAY_SECOND", "DAY_MICROSECOND", "HOUR_MINUTE", "HOUR_SECOND", "HOUR_MICROSECOND", "MINUTE_SECOND",
        "MINUTE_MICROSECOND", "SECOND_MICROSECOND");

    internal static readonly HashSet<string> MysqlSelectModifiers = Set("SQL_NO_CACHE", "SQL_CACHE", "SQL_CALC_FOUND_ROWS", "HIGH_PRIORITY", "SQL_SMALL_RESULT", "SQL_BIG_RESULT", "SQL_BUFFER_RESULT", "DISTINCTROW");

    /// <summary>Cast targets that name an object from a string: the cast resolves a hidden table, function, role or type by name (ASCII case-insensitive, as JavaScript's <c>/i</c> on this pattern).</summary>
    private static readonly HashSet<string> RegTypes = Set("regclass", "regproc", "regprocedure", "regoper", "regoperator", "regtype", "regrole", "regnamespace", "regconfig", "regdictionary", "regcollation");

    internal static bool IsRegType(string raw) => RegTypes.Contains(JsText.AsciiLower(raw));

    /// <summary>The words that may stand right after an alias: clause and join words (they show the word before was an alias).</summary>
    internal static readonly HashSet<string> AliasFollowers = Set(
        "JOIN", "INNER", "LEFT", "RIGHT", "FULL", "CROSS", "NATURAL", "STRAIGHT_JOIN", "WHERE", "GROUP", "ORDER", "HAVING", "LIMIT", "OFFSET", "UNION", "EXCEPT",
        "INTERSECT", "WINDOW", "FETCH", "FOR", "ON", "USING", "FROM", "INTO", "RETURNING");

    /// <summary>
    /// Functions that read INSIDE a JSON value (extract a key or an element, search, open it as rows): a masked key comes out of them as a plain value the
    /// result mask cannot see. Functions that only build JSON from values return a JSON string, which the result mask reads like any other.
    /// </summary>
    private static readonly Regex JsonReaders = new(
        "^(jsonb?_(extract|path|each|array_elements|object_keys|populate|to_record|to_recordset|strip_nulls|set|insert|delete|pretty|typeof|array_length)|json_(value|query|unquote|contains|search|keys|table|length|depth|valid|modify|replace|remove|overlaps|storage)|openjson|isjson|json_path_|jsonb_path_)",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    internal static bool IsJsonFunction(string lower) => JsonReaders.IsMatch(lower);

    /// <summary>The key a CTE name and a reference to it must share: exact text, and the same quoting.</summary>
    internal static string CteKey(string text, bool quoted) => (quoted ? "\"" : "'") + text;

    /// <summary>The name a row (a table, an alias, a CTE) goes by in a comparison with a bare name: ASCII lower case, trailing spaces gone.</summary>
    internal static string RowKey(string name) => JsText.AsciiLower(name).TrimEnd(' ');

    private static bool IsW(SqlToken? t, string value) => t is not null && t.Kind == SqlTokenKind.Word && t.Value == value;

    private static bool IsP(SqlToken? t, string value) => t is not null && t.Kind == SqlTokenKind.Punct && t.Value == value;

    private static bool IsNameTok(SqlToken? t) => t is not null && (t.Kind == SqlTokenKind.Word || t.Kind == SqlTokenKind.Ident);

    private static bool IsAsciiDigits(string text)
    {
        if (text.Length == 0) return false;
        foreach (var c in text) if (c < '0' || c > '9') return false;
        return true;
    }

    /// <summary>The name written for a token in a message.</summary>
    internal static string Show(SqlToken? t)
    {
        if (t is null) return "the end of the text";
        if (t.Kind == SqlTokenKind.Literal) return t.Value == "S" ? "a string literal" : $"the number {t.Raw}";
        var text = t.Kind == SqlTokenKind.Ident ? $"\"{t.Raw}\"" : t.Raw;
        return $"`{(text.Length > 40 ? text[..40] + "..." : text)}`";
    }

    /// <summary>JavaScript's <c>String(number)</c> for a non-negative integer-valued double.</summary>
    internal static string JsNumber(double value)
    {
        if (value < 1e21)
        {
            var r = value.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
            var e = r.IndexOf('E');
            if (e < 0) return r;
            var mantissa = r[..e].Replace(".", string.Empty, StringComparison.Ordinal);
            var exponent = int.Parse(r[(e + 1)..], System.Globalization.CultureInfo.InvariantCulture);
            return mantissa + new string('0', Math.Max(0, exponent + 1 - mantissa.Length));
        }
        var s = value.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        var ei = s.IndexOf('E');
        var digits = ei < 0 ? s : s[..ei];
        var exp = ei < 0 ? s.Length - 1 : int.Parse(s[(ei + 1)..], System.Globalization.CultureInfo.InvariantCulture);
        return digits + "e+" + exp.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>Parses all of <paramref name="tokens"/> as one statement of <paramref name="dialect"/>.</summary>
    /// <summary>
    /// Recognises one statement. <paramref name="parameterNames"/> are the names of the request's parameters: on PostgreSQL the binder rewrites <c>@name</c> to
    /// <c>$n</c> for exactly these names before the text reaches the server, so only they are parameters; any other <c>@name</c> is the prefix operator <c>@</c>
    /// (absolute value) and a column. Any error of the recogniser itself refuses the text (<see cref="InternalRefusal"/>).
    /// </summary>
    internal static GrammarResult Recognise(IReadOnlyList<SqlToken> tokens, SqlGrammarDialect dialect, bool? tsqlWords = null, IReadOnlySet<string>? parameterNames = null)
    {
        try
        {
            var parser = new Parser(tokens, dialect, tsqlWords ?? dialect == SqlGrammarDialect.Mssql, parameterNames);
            return new GrammarResult { Recognition = parser.Statement() };
        }
        catch (Stop e)
        {
            return new GrammarResult { Error = e.Error, Unmodelled = e.Unmodelled };
        }
        catch (Exception)
        {
            return new GrammarResult { Error = InternalRefusal };
        }
    }

    internal sealed class Stop(string error, bool unmodelled = false) : Exception(error)
    {
        internal string Error { get; } = error;

        internal bool Unmodelled { get; } = unmodelled;
    }

    private sealed class Summary
    {
        internal static readonly Summary Other = new(SummaryKind.Other, null, null);
        internal SummaryKind Kind { get; }
        internal Mention? Mention { get; }
        internal StarFact? Star { get; }

        internal Summary(SummaryKind kind, Mention? mention, StarFact? star)
        {
            Kind = kind;
            Mention = mention;
            Star = star;
        }
    }

    private enum SummaryKind { Other, Col, Star }

    private sealed class Candidate
    {
        internal Mention? Mention { get; init; }
        internal StarFact? Star { get; init; }
    }

    private sealed class Parser
    {
        private int p;
        private int depth;
        private string clause = "the query";
        private readonly List<ObjectRef> objects = [];
        private readonly List<Mention> mentions = [];
        private readonly List<StarFact> stars = [];
        private readonly List<BareRef> bareRefs = [];
        private readonly List<BareRef> qualifiers = [];
        private readonly List<int> naturals = [];
        private readonly List<int> aliasLists = [];

        private readonly List<Positional> positionals = [];
        private readonly List<JsonFact> json = [];

        /// <summary>CTE names of the enclosing queries, innermost last.</summary>
        private readonly List<HashSet<string>> cteLevels = [];

        private bool write;
        private bool setOperation;
        private readonly bool pg;
        private readonly bool my;
        private readonly bool ms;
        private readonly bool lite;
        private readonly HashSet<string> alias;
        private readonly HashSet<string> structural;
        private GrammarScope scope = new();

        /// <summary>The plain-item candidates of the outermost select (set while its items are read).</summary>
        private readonly List<Candidate> candidates = [];

        private SelectInfo? outermostInfo;
        private readonly IReadOnlyList<SqlToken> t;
        private readonly SqlGrammarDialect dialect;
        private readonly IReadOnlySet<string>? parameterNames;

        internal Parser(IReadOnlyList<SqlToken> tokens, SqlGrammarDialect dialect, bool tsqlWords, IReadOnlySet<string>? parameterNames)
        {
            t = tokens;
            this.dialect = dialect;
            this.parameterNames = parameterNames;
            pg = dialect == SqlGrammarDialect.Postgres;
            my = dialect == SqlGrammarDialect.Mysql;
            ms = dialect == SqlGrammarDialect.Mssql;
            lite = dialect == SqlGrammarDialect.Sqlite;
            alias = BareAliasOk[dialect];
            structural = tsqlWords ? TsqlReserved : Structural;
        }

        // ── Plumbing ─────────────────────────────────────────────────

        private SqlToken? Tok => p >= 0 && p < t.Count ? t[p] : null;

        private SqlToken? At(int k) => p + k >= 0 && p + k < t.Count ? t[p + k] : null;

        private SqlToken? Abs(int i) => i >= 0 && i < t.Count ? t[i] : null;

        private bool Word(string value, int k = 0) => IsW(At(k), value);

        private bool Punct(string value, int k = 0) => IsP(At(k), value);

        private bool Adjacent(int k)
        {
            var a = At(k);
            var b = At(k + 1);
            return a is not null && b is not null && a.End == b.Start;
        }

        /// <summary>The refusal: the construct (the token where the grammar stopped), where, and what was expected there.</summary>
        private Stop Fail(string expected) => Fail(expected, Tok);

        private Stop Fail(string expected, SqlToken? token)
        {
            var where = token is not null ? $" at position {token.Start + 1}" : string.Empty;
            return new Stop($"This source only accepts queries its checks fully understand: they cannot follow {Show(token)}{where} (expected {expected}). Write the query with the forms the README of the data explorer lists under \"What strict mode accepts\"");
        }

        private void Enter()
        {
            if (++depth > MaxDepth)
            {
                throw new Stop($"This source only accepts queries its checks fully understand: the text nests parentheses, subqueries or expressions more than {MaxDepth} levels deep (flatten it)");
            }
            RuntimeHelpers.EnsureSufficientExecutionStack();
        }

        private void Leave() => depth--;

        private void ExpectPunct(string value, string? expected = null)
        {
            if (!Punct(value)) throw Fail(expected ?? $"`{value}`");
            p++;
        }

        private void ExpectWord(string value, string? expected = null)
        {
            if (!Word(value)) throw Fail(expected ?? $"`{value}`");
            p++;
        }

        private void WithClause(string name, Action run)
        {
            var before = clause;
            clause = name;
            try
            {
                run();
            }
            finally
            {
                clause = before;
            }
        }

        private T WithClause<T>(string name, Func<T> run)
        {
            var before = clause;
            clause = name;
            try
            {
                return run();
            }
            finally
            {
                clause = before;
            }
        }

        private bool IsStructural(SqlToken tk) => tk.Kind == SqlTokenKind.Word && structural.Contains(tk.Value) && !alias.Contains(tk.Value);

        /// <summary>A word or a quoted name that may be a bare alias.</summary>
        private bool IsAliasToken(SqlToken? tk)
        {
            if (tk is null) return false;
            if (tk.Kind == SqlTokenKind.Ident) return true;
            return tk.Kind == SqlTokenKind.Word && !IsStructural(tk);
        }

        // ── Statement ────────────────────────────────────────────────

        internal Recognition Statement()
        {
            var first = Tok;
            if (first is null) throw new Stop("This source only accepts queries its checks fully understand: the text is empty", true);
            if (first.Kind == SqlTokenKind.Punct && first.Value == "(")
            {
                QueryTop();
            }
            else if (first.Kind == SqlTokenKind.Word)
            {
                switch (first.Value)
                {
                    case "SELECT":
                    case "VALUES":
                        QueryTop();
                        break;
                    case "WITH":
                        WithStatement();
                        break;
                    case "INSERT":
                        Insert();
                        break;
                    case "REPLACE":
                        if (my || lite) Insert();
                        else throw new Stop(string.Empty, true);
                        break;
                    case "UPDATE":
                        Update();
                        break;
                    case "EXPLAIN":
                        // Never modelled: a plan of a text is no query the checks follow (the explain operation is the way; it never runs the statement)
                        throw new Stop(string.Empty, true);
                    case "DELETE":
                        Delete();
                        break;
                    default:
                        throw new Stop(string.Empty, true);
                }
            }
            else
            {
                throw new Stop(string.Empty, true);
            }
            if (Punct(";")) p++;
            if (p < t.Count)
            {
                var next = Tok;
                throw new Stop(
                    $"This source only accepts queries its checks fully understand: they cannot follow {Show(next)} at position {(next?.Start ?? 0) + 1} after the end of the statement (run ONE statement, optionally ended by `;`)");
            }
            Finalise();
            return new Recognition
            {
                Objects = objects,
                Mentions = mentions,
                Stars = stars,
                BareRefs = bareRefs,
                Qualifiers = qualifiers,
                Naturals = naturals,
                AliasLists = aliasLists,
                Positionals = positionals,
                Json = json,
                Write = write,
                SetOperation = setOperation,
            };
        }

        private void Finalise()
        {
            // A set operation at the top: no select is "the outermost one" whose items come back by their own names
            if (setOperation) return;
            foreach (var c in candidates)
            {
                if (c.Mention is not null) c.Mention.Plain = true;
                if (c.Star is not null) c.Star.Plain = true;
            }
        }

        private void WithStatement()
        {
            var level = WithPrefix();
            try
            {
                var next = Tok;
                if (IsW(next, "SELECT") || IsW(next, "VALUES") || IsP(next, "(")) QueryTop();
                else if (IsW(next, "INSERT")) Insert();
                else if (IsW(next, "UPDATE")) Update();
                else if (IsW(next, "DELETE")) Delete();
                else throw Fail("SELECT, INSERT, UPDATE or DELETE after the WITH list");
            }
            finally
            {
                cteLevels.Remove(level);
            }
        }

        /// <summary><c>WITH [RECURSIVE] name [(columns)] AS [[NOT] MATERIALIZED] (query) {, ...}</c>; pushes and returns the CTE level (the caller pops it).</summary>
        private HashSet<string> WithPrefix()
        {
            ExpectWord("WITH");
            var recursive = Word("RECURSIVE");
            if (recursive) p++;
            var level = new HashSet<string>(StringComparer.Ordinal);
            cteLevels.Add(level);
            // Where a CTE's own name is the CTE inside its body (live, 2026-12-27): WITH RECURSIVE, SQL Server (implicitly) and SQLite; in PostgreSQL and MySQL
            // without RECURSIVE the name inside the body is the real table
            var selfVisible = recursive || ms || lite;
            for (; ; )
            {
                var n = Tok;
                if (n is null || !(n.Kind == SqlTokenKind.Ident || (n.Kind == SqlTokenKind.Word && !IsStructural(n)))) throw Fail("a CTE name");
                var text = n.Raw;
                var quoted = n.Kind == SqlTokenKind.Ident;
                NameMention(p, n.Raw);
                p++;
                if (Punct("("))
                {
                    // The column names of the CTE
                    aliasLists.Add(p);
                    p++;
                    for (; ; )
                    {
                        if (!IsNameTok(Tok)) throw Fail("a column name");
                        p++;
                        if (Punct(","))
                        {
                            p++;
                            continue;
                        }
                        break;
                    }
                    ExpectPunct(")");
                }
                ExpectWord("AS");
                if (Word("NOT") && Word("MATERIALIZED", 1)) p += 2;
                else if (Word("MATERIALIZED")) p++;
                var key = CteKey(text, quoted);
                if (selfVisible) level.Add(key);
                ExpectPunct("(");
                if (Word("INSERT") || Word("UPDATE") || Word("DELETE") || Word("MERGE")) throw Fail("a SELECT (a data-modifying CTE is not accepted)");
                WithClause("a CTE", () => QuerySub());
                ExpectPunct(")");
                level.Add(key);
                if (Punct(","))
                {
                    p++;
                    continue;
                }
                break;
            }
            return level;
        }

        // ── Queries ──────────────────────────────────────────────────

        /// <summary>The statement's query (<c>top</c>: its first select is the outermost one).</summary>
        private void QueryTop() => Query(true, false);

        /// <summary>A query inside parentheses or a CTE: never the outermost.</summary>
        private void QuerySub(bool exists = false)
        {
            Enter();
            var outer = scope;
            scope = new GrammarScope(outer);
            try
            {
                if (Word("WITH"))
                {
                    var level = WithPrefix();
                    Query(false, exists);
                    cteLevels.Remove(level);
                }
                else
                {
                    Query(false, exists);
                }
            }
            finally
            {
                scope = outer;
                Leave();
            }
        }

        /// <summary>
        /// query := term { (UNION [ALL|DISTINCT] | INTERSECT [ALL|DISTINCT] | EXCEPT [ALL|DISTINCT]) term } [ORDER BY ...] [LIMIT ...] [OFFSET ...] [FETCH ...]
        /// term := select | VALUES rows | '(' query ')'
        /// </summary>
        private void Query(bool top, bool exists)
        {
            SelectInfo? single = null;
            var terms = 0;
            var isSelect = false;
            for (; ; )
            {
                var isFirst = terms == 0;
                var info = QueryTerm(top && isFirst, exists);
                terms++;
                if (isFirst)
                {
                    single = info;
                    isSelect = info is not null;
                }
                var tk = Tok;
                if (tk is not null && tk.Kind == SqlTokenKind.Word && (tk.Value == "UNION" || tk.Value == "INTERSECT" || tk.Value == "EXCEPT" || (tk.Value == "MINUS" && !pg && !ms)))
                {
                    if (top || depth == 0) setOperation = true;
                    p++;
                    if (Word("ALL") || Word("DISTINCT")) p++;
                    continue;
                }
                break;
            }
            if (terms > 1) single = null;
            QueryTail(isSelect ? single : null);
        }

        private SelectInfo? QueryTerm(bool top, bool exists)
        {
            var tk = Tok;
            if (IsP(tk, "("))
            {
                // A parenthesised query: only when a query starts after the run of parentheses
                var k = 1;
                while (IsP(At(k), "("))
                {
                    if (++k > MaxDepth) throw Fail($"nesting of at most {MaxDepth} parentheses");
                }
                if (!(IsW(At(k), "SELECT") || IsW(At(k), "WITH") || IsW(At(k), "VALUES"))) throw Fail("a query in parentheses (SELECT, WITH or VALUES)");
                p++;
                QuerySub(exists);
                ExpectPunct(")");
                return null;
            }
            if (IsW(tk, "VALUES"))
            {
                p++;
                WithClause("a VALUES list", () =>
                {
                    for (; ; )
                    {
                        if (Word("ROW") && my) p++;
                        ExpectPunct("(");
                        ExprList(")");
                        if (Punct(","))
                        {
                            p++;
                            continue;
                        }
                        break;
                    }
                });
                return null;
            }
            if (IsW(tk, "SELECT")) return Select(top, exists);
            throw Fail("SELECT, VALUES or a query in parentheses");
        }

        private SelectInfo Select(bool top, bool exists)
        {
            ExpectWord("SELECT");
            var info = new SelectInfo();
            // Modifiers
            for (; ; )
            {
                var tk = Tok;
                if (tk is null || tk.Kind != SqlTokenKind.Word) break;
                if (tk.Value == "ALL")
                {
                    p++;
                }
                else if (tk.Value == "DISTINCT")
                {
                    p++;
                    if (pg && Word("ON"))
                    {
                        p++;
                        ExpectPunct("(");
                        WithClause("DISTINCT ON", () =>
                        {
                            OrderOrGroupList("DISTINCT ON", info, top);
                            ExpectPunct(")");
                        });
                    }
                }
                else if (my && (MysqlSelectModifiers.Contains(tk.Value) || tk.Value == "STRAIGHT_JOIN"))
                {
                    p++;
                }
                else if (ms && tk.Value == "TOP")
                {
                    p++;
                    WithClause("TOP", () =>
                    {
                        if (Punct("("))
                        {
                            p++;
                            Enter();
                            Expr();
                            Leave();
                            ExpectPunct(")");
                        }
                        else if (Tok is { Kind: SqlTokenKind.Literal, Value: "N" })
                        {
                            p++;
                        }
                        else if (Punct("@"))
                        {
                            Parameter();
                        }
                        else
                        {
                            throw Fail("a number, a parameter or `(expression)` after TOP");
                        }
                    });
                    if (Word("PERCENT")) p++;
                    if (Word("WITH") && Word("TIES", 1)) p += 2;
                }
                else break;
            }
            // Items
            var inScope = scope;
            var starsBefore = stars.Count;
            WithClause("the select list", () => SelectItems(info, top, exists, []));
            // The select list of an EXISTS subquery is exempt for a lone `*` only: any other item next to it is read like anywhere else
            if (exists && info.Items.Count > 1) for (var k = starsBefore; k < stars.Count; k++) stars[k].Exempt = false;
            if (Word("INTO")) throw Fail("no INTO (SELECT ... INTO copies data into a table; read the rows with a plain SELECT)");
            if (Word("FROM"))
            {
                p++;
                WithClause("FROM", () => FromList(inScope));
            }
            if (Word("WHERE"))
            {
                p++;
                WithClause("WHERE", () => Expr());
            }
            if (Word("GROUP") && Word("BY", 1))
            {
                p += 2;
                WithClause("GROUP BY", () =>
                {
                    if (Word("ALL") || Word("DISTINCT")) p++;
                    OrderOrGroupList("GROUP BY", info, top);
                });
                if (Word("WITH") && (Word("ROLLUP", 1) || Word("CUBE", 1))) p += 2;
            }
            if (Word("HAVING"))
            {
                p++;
                WithClause("HAVING", () => Expr());
            }
            if (Word("WINDOW") && (pg || my || lite) && IsNameTok(At(1)) && Word("AS", 2))
            {
                p++;
                WithClause("WINDOW", () =>
                {
                    for (; ; )
                    {
                        if (!IsNameTok(Tok)) throw Fail("a window name");
                        p++;
                        ExpectWord("AS");
                        ExpectPunct("(");
                        WindowSpec();
                        if (Punct(","))
                        {
                            p++;
                            continue;
                        }
                        break;
                    }
                });
            }
            if (top) outermostInfo = info;
            return info;
        }

        /// <summary>
        /// items := item { ',' item }
        /// item := '*' | name '.' '*' | [alias '='] expr [[AS] alias]      (<c>alias =</c> is SQL Server's)
        /// <c>ends</c>: the words/puncts that may follow a complete plain item (for RETURNING and OUTPUT lists more than a select's).
        /// </summary>
        private void SelectItems(SelectInfo info, bool candidate, bool exists, string[] ends)
        {
            for (; ; )
            {
                SelectItem(info, candidate, exists, ends);
                if (Punct(","))
                {
                    p++;
                    continue;
                }
                break;
            }
        }

        private void SelectItem(SelectInfo info, bool candidate, bool exists, string[] ends)
        {
            var start = Tok;
            var startAt = p;
            // A bare `*`
            if (IsP(start, "*"))
            {
                p++;
                var star = StarFactOf(startAt, "*", exists);
                var plainStar = ItemEnds(ends);
                info.Items.Add(new SelectItemInfo(SelectItemKind.Star));
                if (candidate && plainStar) candidates.Add(new Candidate { Star = star });
                return;
            }
            // SQL Server: `alias = expression`
            var aliased = false;
            if (ms && (IsNameTok(start) || start?.Kind == SqlTokenKind.Literal) && Punct("=", 1) && !Punct("=", 2) && !Punct(">", 2))
            {
                if (start!.Kind == SqlTokenKind.Word && structural.Contains(start.Value)) throw Fail("an alias before `=`");
                AliasMention(start);
                p += 2;
                aliased = true;
            }
            var summary = Expr();
            if (summary.Kind == SummaryKind.Star)
            {
                // `alias.*`: a complete item (nothing before or after it within the item)
                var plainItem = !aliased && ItemEnds(ends);
                // The lone `alias.*` of an EXISTS select list is discarded like its `*` (nothing is applied to it: a cast, a call or an operator makes it no complete item)
                if (exists && plainItem) summary.Star!.Exempt = true;
                info.Items.Add(new SelectItemInfo(SelectItemKind.Star));
                if (candidate && plainItem) candidates.Add(new Candidate { Star = summary.Star });
                return;
            }
            // Alias
            var hasAlias = aliased;
            if (Word("AS"))
            {
                p++;
                var a = Tok;
                if (a is not null && (IsNameTok(a) || (a.Kind == SqlTokenKind.Literal && a.Value == "S" && !pg)) && !(a.Kind == SqlTokenKind.Word && IsStructural(a)))
                {
                    AliasMention(a);
                    p++;
                }
                else throw Fail("an alias after AS");
                hasAlias = true;
            }
            else
            {
                var a = Tok;
                if (a is not null && (IsAliasToken(a) || (a.Kind == SqlTokenKind.Literal && a.Value == "S" && !pg)) && AliasWordOk(a, true))
                {
                    AliasMention(a);
                    p++;
                    hasAlias = true;
                }
            }
            if (summary.Kind == SummaryKind.Col)
            {
                info.Items.Add(new SelectItemInfo(SelectItemKind.Column, summary.Mention));
                if (candidate && !hasAlias && ItemEnds(ends)) candidates.Add(new Candidate { Mention = summary.Mention });
            }
            else
            {
                info.Items.Add(new SelectItemInfo(SelectItemKind.Other));
            }
        }

        /// <summary>An alias of a select item is a name a result column goes by: an alias that is a masked column's name is a mention of it (refused as one).</summary>
        private void AliasMention(SqlToken tk) =>
            // JavaScript's raw.slice(1, -1) for a string literal
            NameMention(p, tk.Kind == SqlTokenKind.Literal ? (tk.Raw.Length >= 2 ? tk.Raw[1..^1] : string.Empty) : tk.Raw);

        /// <summary>
        /// A name that stands as an alias (a column alias, a table or derived-table alias, a CTE name): the result and the scope go by it, so an alias that
        /// is a masked or dropped column's name is a mention of that column that is no plain item: refused on a source that masks.
        /// </summary>
        private void NameMention(int at, string name)
        {
            var m = MentionOf(at, name, "alias");
            m.Clause = "an alias";
        }

        /// <summary>
        /// A structural word the dialect still takes as a bare alias (<c>FROM t option, u</c>) is an alias only where what follows shows it: <c>,</c>, <c>)</c>, <c>;</c>, the end of
        /// the text or a clause or join word (<c>FROM t window w AS (...)</c> is a window clause, not the alias <c>window</c>). Other words need no such sign.
        /// </summary>
        private bool AliasWordOk(SqlToken tk, bool itemList)
        {
            if (tk.Kind != SqlTokenKind.Word || !structural.Contains(tk.Value)) return true;
            var n = At(1);
            if (n is null) return true;
            if (n.Kind == SqlTokenKind.Punct) return n.Value == "," || n.Value == ")" || n.Value == ";";
            return n.Kind == SqlTokenKind.Word && (itemList ? n.Value == "FROM" || AliasFollowers.Contains(n.Value) : AliasFollowers.Contains(n.Value));
        }

        /// <summary>Whether the select item just read is complete: <c>,</c>, FROM, the end of the text or <c>;</c> follow (plus <c>ends</c> for RETURNING and OUTPUT lists).</summary>
        private bool ItemEnds(string[] ends)
        {
            var tk = Tok;
            if (tk is null) return true;
            if (tk.Kind == SqlTokenKind.Punct) return tk.Value == ";" || tk.Value == ",";
            if (tk.Kind == SqlTokenKind.Word) return tk.Value == "FROM" || Array.IndexOf(ends, tk.Value) >= 0;
            return false;
        }

        private StarFact StarFactOf(int at, string text, bool exists, bool exempt = false)
        {
            var fact = new StarFact { At = at, Plain = false, Exempt = exempt || exists, Text = text };
            stars.Add(fact);
            return fact;
        }

        /// <summary>
        /// A list of ORDER BY / GROUP BY / DISTINCT ON terms. A term that is a numeric literal expression (<c>2</c>, <c>+2</c>, <c>(2)</c>, <c>2 COLLATE x</c>, <c>1 + 1</c>) is
        /// positional: SQLite reads <c>+2</c>, <c>(2)</c> and <c>2 COLLATE NOCASE</c> as the position, PostgreSQL resolves <c>DISTINCT ON (2)</c> like ORDER BY. <c>N</c> is the position when
        /// the term reduces to one integer, else null (it can point anywhere: refused when the select list holds a masked item or a <c>*</c>).
        /// </summary>
        private void OrderOrGroupList(string kind, SelectInfo? info, bool top)
        {
            for (; ; )
            {
                var startAt = p;
                var before = mentions.Count;
                Expr();
                var numeric = mentions.Count == before ? NumericTerm(startAt, p) : null;
                if (numeric is not null) positionals.Add(new Positional(kind, numeric.Value.N, startAt, top ? info : null));
                if (kind == "ORDER BY")
                {
                    if (Word("ASC") || Word("DESC")) p++;
                    else if (Word("USING") && Tok is not null) throw Fail("ASC or DESC");
                    if (Word("NULLS") && (Word("FIRST", 1) || Word("LAST", 1))) p += 2;
                }
                if (Punct(","))
                {
                    p++;
                    continue;
                }
                break;
            }
        }

        /// <summary>
        /// Whether the tokens <c>[from, to)</c> are a numeric literal expression: only numbers, operators, parentheses and <c>COLLATE name</c> (no name, no call, no
        /// parameter). <c>N</c> is its value when it reduces to one integer (<c>2</c>, <c>+2</c>, <c>(2)</c>, <c>2 COLLATE NOCASE</c>), else null.
        /// </summary>
        private (double? N, bool Ok)? NumericTerm(int from, int to)
        {
            var numbers = 0;
            double? only = null;
            var simple = true;
            for (var k = from; k < to; k++)
            {
                var tk = Abs(k)!;
                if (tk.Kind == SqlTokenKind.Literal)
                {
                    if (tk.Value != "N") return null;
                    numbers++;
                    only = IsAsciiDigits(tk.Raw) ? double.Parse(tk.Raw, System.Globalization.CultureInfo.InvariantCulture) : null;
                }
                else if (tk.Kind == SqlTokenKind.Punct)
                {
                    if (tk.Value == "+" || tk.Value == "(" || tk.Value == ")") continue;
                    if (tk.Value == "," || tk.Value == "." || tk.Value == ";" || tk.Value == "[" || tk.Value == "]" || tk.Value == ":" || tk.Value == "@" || tk.Value == "$" || tk.Value == "?") return null;
                    simple = false;
                }
                else if (tk.Kind == SqlTokenKind.Word && tk.Value == "COLLATE")
                {
                    // `COLLATE name` (or `COLLATE "name"`): the collation is no value
                    k++;
                    while (k + 2 < to && Abs(k + 1) is { Kind: SqlTokenKind.Punct, Value: "." }) k += 2;
                }
                else
                {
                    return null;
                }
            }
            if (numbers == 0) return null;
            return (simple && numbers == 1 ? only : null, true);
        }

        /// <summary>ORDER BY, LIMIT, OFFSET, FETCH after a query (for a single select: its info, for positions).</summary>
        private void QueryTail(SelectInfo? info)
        {
            var top = info is not null && depth == 0;
            if (Word("ORDER") && Word("BY", 1))
            {
                p += 2;
                WithClause("ORDER BY", () => OrderOrGroupList("ORDER BY", info, top));
                if (Word("WITH") && Word("ROLLUP", 1)) p += 2;
            }
            // LIMIT n [OFFSET m] | LIMIT m, n | LIMIT ALL; OFFSET n [ROW|ROWS]; FETCH {FIRST|NEXT} [n] [PERCENT] {ROW|ROWS} {ONLY|WITH TIES}
            WithClause("LIMIT", () =>
            {
                if (Word("LIMIT") && !ms)
                {
                    p++;
                    if (Word("ALL")) p++;
                    else
                    {
                        Expr();
                        if (Punct(",") && (my || lite))
                        {
                            p++;
                            Expr();
                        }
                    }
                }
                if (Word("OFFSET"))
                {
                    p++;
                    Expr();
                    if (Word("ROW") || Word("ROWS")) p++;
                }
                if (Word("FETCH") && (Word("FIRST", 1) || Word("NEXT", 1)))
                {
                    p += 2;
                    if (!(Word("ROW") || Word("ROWS")))
                    {
                        Expr();
                        if (Word("PERCENT")) p++;
                    }
                    if (Word("ROW") || Word("ROWS")) p++;
                    else throw Fail("ROW or ROWS");
                    if (Word("ONLY")) p++;
                    else if (Word("WITH") && Word("TIES", 1)) p += 2;
                    else throw Fail("ONLY or WITH TIES");
                }
            });
            var tk = Tok;
            if (IsW(tk, "FOR"))
            {
                var k = At(1);
                if (IsW(k, "JSON") || IsW(k, "XML")) throw Fail("no FOR JSON or FOR XML (select the columns and read the rows as they are)");
                // `FOR SHARE [OF t, ...] [NOWAIT | SKIP LOCKED]` (PostgreSQL, MySQL) reads the same rows; the read-only check decides whether a source may take locks
                if (IsW(k, "SHARE") && (pg || my))
                {
                    p += 2;
                    if (Word("OF"))
                    {
                        p++;
                        for (; ; )
                        {
                            if (!IsNameTok(Tok)) throw Fail("a table name after OF");
                            p++;
                            while (Punct(".") && IsNameTok(At(1))) p += 2;
                            if (Punct(","))
                            {
                                p++;
                                continue;
                            }
                            break;
                        }
                    }
                    if (Word("NOWAIT")) p++;
                    else if (Word("SKIP") && Word("LOCKED", 1)) p += 2;
                }
                else
                {
                    throw Fail("no FOR UPDATE locks (FOR SHARE is the lock that is followed)");
                }
            }
            else if (IsW(tk, "LOCK") && my && Word("IN", 1) && Word("SHARE", 2) && Word("MODE", 3))
            {
                p += 4;
            }
            if (IsW(Tok, "OPTION") && ms && depth == 0) TsqlHints();
            var end = Tok;
            if (IsW(end, "OPTION") && ms) throw Fail("OPTION (...) at the end of the statement only");
            if (IsW(end, "LOCK") || IsW(end, "INTO")) throw Fail("the end of the query");
        }

        /// <summary>SQL Server's <c>OPTION (hint, ...)</c> with the hints of <see cref="TsqlQueryHints"/> (others are not followed).</summary>
        private void TsqlHints()
        {
            p++;
            ExpectPunct("(", "`(` after OPTION");
            for (; ; )
            {
                string[]? matched = null;
                foreach (var pattern in TsqlQueryHints)
                {
                    var all = true;
                    for (var k = 0; k < pattern.Length && all; k++)
                    {
                        var tk = At(k);
                        all = pattern[k] == "#" ? tk is { Kind: SqlTokenKind.Literal, Value: "N" } && IsAsciiDigits(tk.Raw) : IsW(tk, pattern[k]);
                    }
                    if (all)
                    {
                        matched = pattern;
                        break;
                    }
                }
                if (matched is null) throw Fail("a query hint (RECOMPILE, MAXDOP n, FAST n, FORCE ORDER, HASH JOIN, ...; other hints are not followed)");
                p += matched.Length;
                if (Punct(","))
                {
                    p++;
                    continue;
                }
                break;
            }
            ExpectPunct(")");
        }

        // ── FROM ─────────────────────────────────────────────────────

        private void FromList(GrammarScope sc)
        {
            for (; ; )
            {
                FromItem(sc);
                if (Punct(","))
                {
                    p++;
                    continue;
                }
                break;
            }
        }

        private void FromItem(GrammarScope sc)
        {
            Enter();
            TablePrimary(sc);
            for (; ; )
            {
                if (!JoinStarts()) break;
                Join(sc);
            }
            Leave();
        }

        private bool JoinStarts()
        {
            var tk = Tok;
            if (tk is null || tk.Kind != SqlTokenKind.Word) return false;
            switch (tk.Value)
            {
                case "JOIN":
                case "INNER":
                case "LEFT":
                case "RIGHT":
                case "FULL":
                case "NATURAL":
                    return true;
                case "CROSS":
                    return true;
                case "OUTER":
                    return ms && Word("APPLY", 1);
                case "STRAIGHT_JOIN":
                    return my;
                default:
                    return false;
            }
        }

        private void Join(GrammarScope sc)
        {
            var natural = false;
            var cross = false;
            var straight = false;
            var joinKindWritten = false;
            if (Word("STRAIGHT_JOIN")) straight = true;
            if (Word("NATURAL"))
            {
                natural = true;
                p++;
                if (Word("INNER")) p++;
                else if (Word("LEFT") || Word("RIGHT") || Word("FULL"))
                {
                    p++;
                    if (Word("OUTER")) p++;
                }
            }
            else if (Word("CROSS"))
            {
                p++;
                if (Word("APPLY"))
                {
                    if (!ms) throw Fail("JOIN after CROSS");
                    p++;
                    Apply(sc);
                    return;
                }
                cross = true;
            }
            else if (Word("OUTER"))
            {
                p++;
                ExpectWord("APPLY");
                Apply(sc);
                return;
            }
            else if (Word("INNER"))
            {
                p++;
                joinKindWritten = true;
            }
            else if (Word("LEFT") || Word("RIGHT") || Word("FULL"))
            {
                p++;
                if (Word("OUTER")) p++;
                joinKindWritten = true;
            }
            var tk = Tok;
            if (ms && tk is not null && tk.Kind == SqlTokenKind.Word && (tk.Value == "LOOP" || tk.Value == "HASH" || tk.Value == "MERGE") && Word("JOIN", 1) && joinKindWritten)
            {
                // `INNER HASH JOIN`, `LEFT OUTER LOOP JOIN`: the join algorithm, the same rows
                p++;
            }
            else if (ms && tk is not null && tk.Kind == SqlTokenKind.Word && (tk.Value == "LOOP" || tk.Value == "HASH" || tk.Value == "MERGE" || tk.Value == "REMOTE") && Word("JOIN", 1))
            {
                throw Fail("JOIN (a join hint is accepted after INNER, LEFT, RIGHT or FULL [OUTER] only; REMOTE is not followed)");
            }
            if (straight) p++;
            else ExpectWord("JOIN");
            TablePrimary(sc);
            // A join inside the right side without its own condition (`a JOIN b JOIN c ON .. ON ..`) is not followed
            if (natural)
            {
                // The caller refuses it on a source that masks columns (it merges columns by name)
                naturals.Add(p - 1);
            }
            else if (Word("ON"))
            {
                p++;
                WithClause("ON", () => Expr());
            }
            else if (Word("USING") && Punct("(", 1))
            {
                p += 2;
                WithClause("USING", () =>
                {
                    for (; ; )
                    {
                        var n = Tok;
                        if (!IsNameTok(n)) throw Fail("a column name in USING (...)");
                        MentionOf(p, n!.Raw, "column");
                        p++;
                        if (Punct(","))
                        {
                            p++;
                            continue;
                        }
                        break;
                    }
                });
                ExpectPunct(")");
                // PostgreSQL 16: `USING (id) AS j`
                if (pg && Word("AS"))
                {
                    p++;
                    if (!IsNameTok(Tok)) throw Fail("an alias");
                    p++;
                }
            }
            else if (!cross && !(my || lite))
            {
                throw Fail("ON <condition> or USING (<columns>) after the joined table");
            }
        }

        /// <summary><c>CROSS APPLY (query) alias</c> / <c>OUTER APPLY (query) alias</c> (SQL Server).</summary>
        private void Apply(GrammarScope sc)
        {
            if (!Punct("(")) throw Fail("a subquery in parentheses after APPLY (table functions are not followed)");
            Derived(sc);
        }

        /// <summary><c>( query ) alias</c>: the subquery reads with the enclosing scopes visible (LATERAL, APPLY) and needs an alias.</summary>
        private void Derived(GrammarScope sc)
        {
            ExpectPunct("(");
            if (!(Word("SELECT") || Word("WITH") || Punct("("))) throw Fail("a subquery (SELECT ...; VALUES lists and table constructors are not followed)");
            WithClause("a subquery", () => QuerySub());
            ExpectPunct(")");
            TableAlias(sc, true);
        }

        private void TablePrimary(GrammarScope sc)
        {
            var tk = Tok;
            if (tk is null) throw Fail("a table name or a subquery");
            // LATERAL (PostgreSQL, MySQL): only with a subquery
            if (IsW(tk, "LATERAL") && (pg || my))
            {
                p++;
                if (!Punct("(")) throw Fail("a subquery in parentheses after LATERAL (table functions are not followed)");
                Derived(sc);
                return;
            }
            if (IsP(tk, "("))
            {
                // A subquery, or a parenthesised join
                var k = 1;
                while (IsP(At(k), "("))
                {
                    if (++k > MaxDepth) throw Fail($"nesting of at most {MaxDepth} parentheses");
                }
                var first = At(k);
                if (IsW(first, "SELECT") || IsW(first, "WITH"))
                {
                    Derived(sc);
                    return;
                }
                p++;
                Enter();
                FromItem(sc);
                Leave();
                ExpectPunct(")");
                if (Word("AS") || (IsAliasToken(Tok) && !JoinStarts())) throw Fail("no alias on a parenthesised join (alias each table inside)");
                return;
            }
            if (tk.Kind == SqlTokenKind.Literal) throw Fail("a table name (VALUES lists and table constructors are not followed)");
            if (IsW(tk, "ONLY")) throw Fail("a table name (ONLY is not followed)");
            if (IsW(tk, "TABLE") || IsW(tk, "VALUES") || IsW(tk, "ROWS")) throw Fail("a table name or a subquery");
            // MySQL's `FROM DUAL`: no table (the word is reserved; `DUAL` is never a table there)
            if (my && IsW(tk, "DUAL") && !Punct(".", 1) && !Punct("(", 1))
            {
                p++;
                return;
            }
            var nameAt = p;
            var parts = TableName();
            // A function in the FROM list, or a T-SQL table hint written in parentheses
            if (Punct("("))
            {
                if (LegacyHint())
                {
                    p += 3;
                    RecordTable(parts, nameAt, sc);
                    TableAlias(sc, false, parts);
                    TableTrailers();
                    return;
                }
                var name = string.Join(".", parts.Select(x => x.Text));
                throw Fail($"a table name (the function call {name}(...) in FROM is not followed; table-valued functions are not accepted)", Abs(nameAt));
            }
            RecordTable(parts, nameAt, sc);
            if (my && Word("PARTITION") && Punct("(", 1))
            {
                p += 2;
                for (; ; )
                {
                    if (!IsNameTok(Tok)) throw Fail("a partition name");
                    p++;
                    if (Punct(","))
                    {
                        p++;
                        continue;
                    }
                    break;
                }
                ExpectPunct(")");
            }
            TableAlias(sc, false, parts);
            TableTrailers();
        }

        /// <summary>SQL Server's table hint in parentheses without WITH: exactly one hint word (live: <c>(NOLOCK)</c> works, <c>(NOLOCK, ROWLOCK)</c> is a syntax error).</summary>
        private bool LegacyHint() => ms && Punct("(") && At(1) is { Kind: SqlTokenKind.Word } h && TsqlTableHints.Contains(h.Value) && Punct(")", 2);

        /// <summary>Hints, sampling and index hints that follow a table and its alias.</summary>
        private void TableTrailers()
        {
            for (; ; )
            {
                if (LegacyHint())
                {
                    p += 3;
                    continue;
                }
                var tk = Tok;
                if (tk is null || tk.Kind != SqlTokenKind.Word) return;
                if (ms && tk.Value == "WITH" && Punct("(", 1))
                {
                    p += 2;
                    for (; ; )
                    {
                        var h = Tok;
                        if (!(h is not null && h.Kind == SqlTokenKind.Word && TsqlTableHints.Contains(h.Value))) throw Fail($"a table hint ({string.Join(", ", TsqlTableHintList.Take(8))}, ...)");
                        p++;
                        if (Punct(","))
                        {
                            p++;
                            continue;
                        }
                        break;
                    }
                    ExpectPunct(")");
                    continue;
                }
                if (tk.Value == "TABLESAMPLE" && (pg || ms))
                {
                    p++;
                    WithClause("TABLESAMPLE", () =>
                    {
                        if (pg)
                        {
                            if (!IsNameTok(Tok)) throw Fail("a sampling method (BERNOULLI or SYSTEM)");
                            p++;
                        }
                        else if (Word("SYSTEM"))
                        {
                            p++;
                        }
                        ExpectPunct("(");
                        ExprList(")", ms);
                        if (Word("REPEATABLE"))
                        {
                            p++;
                            ExpectPunct("(");
                            ExprList(")");
                        }
                    });
                    continue;
                }
                if (my && (tk.Value == "USE" || tk.Value == "FORCE" || tk.Value == "IGNORE") && (Word("INDEX", 1) || Word("KEY", 1)))
                {
                    p += 2;
                    if (Word("FOR"))
                    {
                        p++;
                        if (Word("JOIN")) p++;
                        else if ((Word("ORDER") || Word("GROUP")) && Word("BY", 1)) p += 2;
                        else throw Fail("JOIN, ORDER BY or GROUP BY");
                    }
                    ExpectPunct("(");
                    if (!Punct(")"))
                    {
                        for (; ; )
                        {
                            if (!IsNameTok(Tok)) throw Fail("an index name");
                            p++;
                            if (Punct(","))
                            {
                                p++;
                                continue;
                            }
                            break;
                        }
                    }
                    ExpectPunct(")");
                    continue;
                }
                if (lite && tk.Value == "INDEXED" && Word("BY", 1) && IsNameTok(At(2)))
                {
                    p += 3;
                    continue;
                }
                if (lite && tk.Value == "NOT" && Word("INDEXED", 1))
                {
                    p += 2;
                    continue;
                }
                if (tk.Value == "PIVOT" || tk.Value == "UNPIVOT") throw Fail("no PIVOT or UNPIVOT");
                if (tk.Value == "FOR" && Word("SYSTEM_TIME", 1)) throw Fail("no FOR SYSTEM_TIME");
                return;
            }
        }

        /// <summary><c>[AS] alias</c>; <c>required</c> for a subquery. A column alias list after it is not followed.</summary>
        private void TableAlias(GrammarScope sc, bool required, List<Patterns.SqlNamePart>? parts = null)
        {
            string? name = null;
            if (Word("AS"))
            {
                p++;
                var a = Tok;
                if (a is null || !(a.Kind == SqlTokenKind.Ident || (a.Kind == SqlTokenKind.Word && !IsStructural(a)))) throw Fail("an alias after AS");
                name = a.Raw;
                NameMention(p, name);
                p++;
            }
            else
            {
                var a = Tok;
                if (a is not null && IsAliasToken(a) && AliasWordOk(a, false) && !(ms && a.Kind == SqlTokenKind.Word && (a.Value == "WITH" || a.Value == "TABLESAMPLE")))
                {
                    // A word that starts a join, a clause or a hint is no alias (structural words are excluded already; dialect words follow)
                    if (a.Kind == SqlTokenKind.Word && IsTrailerWord(a))
                    {
                        name = null;
                    }
                    else
                    {
                        name = a.Raw;
                        NameMention(p, name);
                        p++;
                    }
                }
            }
            if (name is null)
            {
                if (required) throw Fail("an alias after the subquery (`(SELECT ...) AS name`)");
            }
            else
            {
                sc.Rows.Add(RowKey(name));
                if (Punct("(") && !LegacyHint()) throw Fail("no column alias list after the alias (`AS x(a, b)` renames columns; alias the columns in the subquery instead)");
            }
        }

        /// <summary>Dialect words that follow a table without being its alias (index hints, <c>NATURAL</c>, ...).</summary>
        private bool IsTrailerWord(SqlToken tk)
        {
            if (my) return tk.Value == "USE" || tk.Value == "FORCE" || tk.Value == "IGNORE" || tk.Value == "PARTITION" || (tk.Value == "LOCK" && Word("IN", 1) && Word("SHARE", 2));
            if (lite) return tk.Value == "INDEXED" || tk.Value == "NOT";
            return false;
        }

        private void RecordTable(List<Patterns.SqlNamePart> parts, int at, GrammarScope sc)
        {
            sc.Rows.Add(RowKey(parts[^1].Text));
            if (parts.Count == 1 && IsCte(parts[0])) return;
            objects.Add(new ObjectRef(parts, at));
        }

        private bool IsCte(Patterns.SqlNamePart part)
        {
            var key = CteKey(part.Text, part.Quoted);
            for (var i = cteLevels.Count - 1; i >= 0; i--) if (cteLevels[i].Contains(key)) return true;
            return false;
        }

        /// <summary>A table name: <c>[[catalog.]schema.]name</c> (an empty schema in SQL Server's <c>db..table</c>; <c>#temp</c> tables in SQL Server).</summary>
        private List<Patterns.SqlNamePart> TableName()
        {
            var parts = new List<Patterns.SqlNamePart>();
            var first = Tok;
            if (ms && IsP(first, "#"))
            {
                // `#local`: a name of this session; `##global` is every session's and is refused
                var second = At(1);
                if (IsP(second, "#") && Adjacent(0)) throw Fail("a table name (global temporary tables `##name` are not accepted)");
                if (!IsNameTok(second) || !Adjacent(0)) throw Fail("a table name");
                parts.Add(new Patterns.SqlNamePart($"#{second!.Raw}", false));
                p += 2;
            }
            else if (first is not null && (first.Kind == SqlTokenKind.Ident || (first.Kind == SqlTokenKind.Word && !structural.Contains(first.Value))))
            {
                if (ms && first.Kind == SqlTokenKind.Ident && first.Raw.StartsWith("##", StringComparison.Ordinal)) throw Fail("a table name (global temporary tables `##name` are not accepted)");
                parts.Add(new Patterns.SqlNamePart(first.Raw, first.Kind == SqlTokenKind.Ident));
                p++;
            }
            else
            {
                throw Fail("a table name (a plain or quoted name, optionally schema-qualified)");
            }
            while (Punct("."))
            {
                var n = At(1);
                if (ms && IsP(n, "."))
                {
                    // `db..table`
                    parts.Add(new Patterns.SqlNamePart(string.Empty, false));
                    p++;
                    continue;
                }
                if (!(n is not null && (n.Kind == SqlTokenKind.Ident || (n.Kind == SqlTokenKind.Word && !structural.Contains(n.Value)))))
                {
                    if (IsP(n, "*")) throw Fail("a table name (`name.*` is not a table)");
                    throw Fail("a name after the dot");
                }
                if (parts.Count >= MaxNamePartsFollowed) throw Fail($"a table name of at most {MaxNamePartsFollowed} parts (catalog.schema.name; linked-server names are not accepted)", n);
                parts.Add(new Patterns.SqlNamePart(n.Raw, n.Kind == SqlTokenKind.Ident));
                p += 2;
            }
            return parts;
        }

        // ── Expressions ──────────────────────────────────────────────

        /// <summary>The summary of an expression: a lone column, a lone <c>alias.*</c>, or anything else.</summary>
        private Summary Expr(bool noAnd = false, bool noIn = false) => ExprCore(noAnd, noIn);

        private void ExprList(string close, bool allowTail = false)
        {
            Enter();
            if (Punct(close))
            {
                p++;
                Leave();
                return;
            }
            for (; ; )
            {
                Expr();
                if (allowTail && (Word("PERCENT") || Word("ROWS"))) p++;
                if (Punct(","))
                {
                    p++;
                    continue;
                }
                break;
            }
            ExpectPunct(close);
            Leave();
        }

        /// <summary>
        /// Every production that can call itself (directly or through another) goes through <c>Enter()</c>: <see cref="RecursiveProductions"/> lists them. <c>ExprCore</c> is the
        /// one entry of every expression (and <c>BETWEEN a AND b</c> re-enters it), so no expression nests past <see cref="MaxDepth"/>.
        /// </summary>
        private Summary ExprCore(bool noAnd, bool noIn)
        {
            Enter();
            try
            {
                return ExprLoop(noAnd, noIn);
            }
            finally
            {
                Leave();
            }
        }

        private Summary ExprLoop(bool noAnd, bool noIn)
        {
            var summary = Operand();
            for (; ; )
            {
                var tk = Tok;
                if (tk is null) break;
                if (tk.Kind == SqlTokenKind.Punct)
                {
                    var op = OperatorAt();
                    if (op is null) break;
                    if (JsonOperators.Contains(op.Value.Text)) json.Add(new JsonFact(p, op.Value.Text));
                    p += op.Value.Length;
                    // `= ANY (...)`, `<> ALL (...)`
                    if (Comparisons.Contains(op.Value.Text) && (Word("ANY") || Word("SOME") || Word("ALL")) && Punct("(", 1))
                    {
                        p += 2;
                        SubqueryOrList();
                        summary = Summary.Other;
                        continue;
                    }
                    Operand();
                    summary = Summary.Other;
                    continue;
                }
                if (tk.Kind != SqlTokenKind.Word) break;
                var v = tk.Value;
                if (v == "AND" || v == "OR" || v == "XOR")
                {
                    if (noAnd && v != "XOR") break;
                    p++;
                    Operand();
                    summary = Summary.Other;
                    continue;
                }
                if ((v == "DIV" || v == "MOD") && my)
                {
                    p++;
                    Operand();
                    summary = Summary.Other;
                    continue;
                }
                if (v == "IS")
                {
                    p++;
                    if (Word("NOT")) p++;
                    if (Word("NULL") || Word("TRUE") || Word("FALSE") || Word("UNKNOWN")) p++;
                    else if (Word("DISTINCT") && Word("FROM", 1))
                    {
                        p += 2;
                        Operand();
                    }
                    else if (lite && !Word("JSON"))
                    {
                        Operand();
                    }
                    else if (Word("JSON"))
                    {
                        p++;
                    }
                    else throw Fail("NULL, TRUE, FALSE, UNKNOWN or DISTINCT FROM after IS");
                    summary = Summary.Other;
                    continue;
                }
                if (v == "ISNULL" || v == "NOTNULL")
                {
                    if (ms) break;
                    p++;
                    summary = Summary.Other;
                    continue;
                }
                var not = false;
                var k = 0;
                if (v == "NOT")
                {
                    not = true;
                    k = 1;
                }
                var w = At(k);
                if (w is not null && w.Kind == SqlTokenKind.Word)
                {
                    if (w.Value == "BETWEEN")
                    {
                        p += k + 1;
                        if (Word("SYMMETRIC") || Word("ASYMMETRIC")) p++;
                        ExprCore(true, noIn);
                        ExpectWord("AND", "AND in BETWEEN ... AND ...");
                        ExprCore(true, noIn);
                        summary = Summary.Other;
                        continue;
                    }
                    if (w.Value == "IN" && !noIn)
                    {
                        p += k + 1;
                        if (!Punct("(")) throw Fail("a list or a subquery in parentheses after IN (`IN <table>` is not followed)");
                        p++;
                        SubqueryOrList();
                        summary = Summary.Other;
                        continue;
                    }
                    if (w.Value == "LIKE" || w.Value == "ILIKE" || w.Value == "RLIKE" || w.Value == "REGEXP" || w.Value == "GLOB" || w.Value == "MATCH")
                    {
                        p += k + 1;
                        Operand();
                        if (Word("ESCAPE"))
                        {
                            p++;
                            Operand();
                        }
                        summary = Summary.Other;
                        continue;
                    }
                    if (w.Value == "SIMILAR" && Word("TO", k + 1))
                    {
                        p += k + 2;
                        Operand();
                        if (Word("ESCAPE"))
                        {
                            p++;
                            Operand();
                        }
                        summary = Summary.Other;
                        continue;
                    }
                    if (w.Value == "MEMBER" && my) throw Fail("a plain expression (MEMBER OF is not followed)");
                }
                if (not) throw Fail("LIKE, IN, BETWEEN or SIMILAR TO after NOT");
                break;
            }
            return summary;
        }

        /// <summary>The binary operator at the cursor: the longest known one made of adjacent punctuation tokens.</summary>
        private (string Text, int Length)? OperatorAt()
        {
            var text = string.Empty;
            (string Text, int Length)? best = null;
            for (var k = 0; k < 4; k++)
            {
                var tk = At(k);
                if (tk is null || tk.Kind != SqlTokenKind.Punct) break;
                if (k > 0 && !Adjacent(k - 1)) break;
                text += tk.Value;
                if (Operators.Contains(text)) best = (text, k + 1);
            }
            // `::` is a cast, `=>` a named argument: neither is a binary operator
            if (best is not null && best.Value.Text == "::") return null;
            return best;
        }

        /// <summary><c>( ... )</c> after <c>IN (</c> or <c>ANY (</c>: a subquery or an expression list; the open parenthesis is consumed.</summary>
        private void SubqueryOrList()
        {
            if (Word("SELECT") || Word("WITH") || Word("VALUES"))
            {
                WithClause("a subquery", () => QuerySub());
                ExpectPunct(")");
            }
            else
            {
                WithClause("an expression", () => ExprList(")"));
            }
        }

        /// <summary>One operand with its prefix operators and postfix forms.</summary>
        private Summary Operand()
        {
            // Prefix operators (a loop, so a long run of them cannot recurse)
            var prefixed = false;
            for (; ; )
            {
                var tk = Tok;
                if (tk is not null && tk.Kind == SqlTokenKind.Punct && PrefixOperators.Contains(tk.Value))
                {
                    p++;
                    prefixed = true;
                    continue;
                }
                if (IsW(tk, "NOT") && !Word("LIKE", 1))
                {
                    p++;
                    prefixed = true;
                    continue;
                }
                if (IsW(tk, "BINARY") && my)
                {
                    p++;
                    prefixed = true;
                    continue;
                }
                // PostgreSQL: `@` is the prefix operator "absolute value" (`@id` reads the column `id`); it is a parameter only where the binder will rewrite it
                if (pg && tk is not null && tk.Kind == SqlTokenKind.Punct && PgPrefixOperators.Contains(tk.Value) && !IsBoundParameter())
                {
                    p++;
                    prefixed = true;
                    continue;
                }
                break;
            }
            var summary = Primary();
            summary = Postfix(summary);
            return prefixed ? Summary.Other : summary;
        }

        private Summary Postfix(Summary summary)
        {
            for (; ; )
            {
                var tk = Tok;
                if (tk is null) return summary;
                if (tk.Kind == SqlTokenKind.Punct)
                {
                    if (tk.Value == ":" && Punct(":", 1) && Adjacent(0))
                    {
                        p += 2;
                        CastType();
                        summary = Summary.Other;
                        continue;
                    }
                    if (tk.Value == "[" && pg)
                    {
                        p++;
                        Enter();
                        for (; ; )
                        {
                            if (!Punct(":") && !Punct("]")) Expr();
                            if (Punct(":"))
                            {
                                p++;
                                continue;
                            }
                            break;
                        }
                        Leave();
                        ExpectPunct("]");
                        summary = Summary.Other;
                        continue;
                    }
                    if (tk.Value == "." && AfterClose())
                    {
                        // `(expression).field` or `call(...).method(...)`
                        var n = At(1);
                        if (IsP(n, "*")) throw Fail("no `(expression).*` (a whole row used as a value)");
                        if (!IsNameTok(n)) throw Fail("a field name after the dot");
                        MentionOf(p + 1, n!.Raw, "field");
                        p += 2;
                        if (Punct("("))
                        {
                            p++;
                            CallArgs(JsText.AsciiLower(n.Raw));
                        }
                        summary = Summary.Other;
                        continue;
                    }
                    return summary;
                }
                if (tk.Kind == SqlTokenKind.Word)
                {
                    if (tk.Value == "COLLATE")
                    {
                        p++;
                        if (!IsNameTok(Tok) && Tok?.Kind != SqlTokenKind.Literal) throw Fail("a collation name");
                        p++;
                        while (Punct(".") && IsNameTok(At(1))) p += 2;
                        summary = Summary.Other;
                        continue;
                    }
                    if (tk.Value == "AT" && Word("TIME", 1) && Word("ZONE", 2))
                    {
                        p += 3;
                        Enter();
                        try
                        {
                            Operand();
                        }
                        finally
                        {
                            Leave();
                        }
                        summary = Summary.Other;
                        continue;
                    }
                    if (tk.Value == "AT" && Word("LOCAL", 1))
                    {
                        p += 2;
                        summary = Summary.Other;
                        continue;
                    }
                }
                return summary;
            }
        }

        /// <summary>Whether the token before the cursor closes an expression (<c>)</c> or <c>]</c>).</summary>
        private bool AfterClose()
        {
            var before = Abs(p - 1);
            return IsP(before, ")") || IsP(before, "]");
        }

        private Summary Primary()
        {
            var tk = Tok;
            if (tk is null) throw Fail("an expression");
            switch (tk.Kind)
            {
                case SqlTokenKind.Literal:
                    p++;
                    return Summary.Other;
                case SqlTokenKind.Punct:
                    return PrimaryPunct(tk);
                case SqlTokenKind.Ident:
                    if (tk.Dq && !Punct(".", 1) && !Punct("(", 1))
                    {
                        // A string where a value stands (MySQL without ANSI_QUOTES); the ANSI reading reads a name and is checked too
                        p++;
                        return Summary.Other;
                    }
                    return NameOrCall();
                default:
                    return PrimaryWord(tk);
            }
        }

        private Summary PrimaryPunct(SqlToken tk)
        {
            switch (tk.Value)
            {
                case "(":
                    {
                        p++;
                        Enter();
                        try
                        {
                            if (Word("SELECT") || Word("WITH"))
                            {
                                WithClause("a subquery", () => QuerySub());
                                ExpectPunct(")");
                                return Summary.Other;
                            }
                            if (Punct(")"))
                            {
                                // `()`: an empty grouping set
                                p++;
                                return Summary.Other;
                            }
                            WithClause("an expression", () =>
                            {
                                for (; ; )
                                {
                                    Expr();
                                    if (Punct(","))
                                    {
                                        p++;
                                        continue;
                                    }
                                    break;
                                }
                            });
                            if (Word("UNION") || Word("INTERSECT") || Word("EXCEPT")) throw Fail("a plain expression in parentheses (a set operation of parenthesised queries is not followed inside an expression)");
                            ExpectPunct(")");
                        }
                        finally
                        {
                            Leave();
                        }
                        return Summary.Other;
                    }
                case "?":
                    p++;
                    if (Tok is { Kind: SqlTokenKind.Literal, Value: "N" } && Adjacent(-1)) p++;
                    return Summary.Other;
                case ":":
                case "$":
                    // SQL Server has no `$name` parameters: `$IDENTITY`, `$ROWGUID` and `$action` read the identity column, the rowguid column or the MERGE action under another name
                    if (ms) throw Fail("an expression (`$IDENTITY`, `$ROWGUID` and `$action` stand for columns under another name and are not followed)");
                    if (IsNameTok(At(1)) && Adjacent(0))
                    {
                        p += 2;
                        return Summary.Other;
                    }
                    throw Fail("a value");
                case "@":
                    return Parameter();
                case "*":
                    throw Fail("an expression (`*` stands only as a whole select item or inside COUNT(...))");
                default:
                    throw Fail("an expression");
            }
        }

        /// <summary><c>@name</c>, <c>@@name</c>, <c>@@global.name</c> (variables and parameters).</summary>
        private Summary Parameter()
        {
            p++;
            if (Punct("@") && Adjacent(-1)) p++;
            if (!IsNameTok(Tok) || !Adjacent(-1)) throw Fail("a parameter name after `@`");
            p++;
            while (Punct(".") && IsNameTok(At(1)) && my) p += 2;
            return Summary.Other;
        }

        /// <summary>
        /// PostgreSQL: whether the <c>@</c> at the cursor starts <c>@name</c> with <c>name</c> one of the request's parameters (the binder rewrites it to <c>$n</c>: the server never
        /// sees the <c>@</c>). Exact name, no space between; the same rule the binder applies (it binds only when the request has parameters).
        /// </summary>
        private bool IsBoundParameter()
        {
            var n = At(1);
            return parameterNames is not null && n is not null && IsNameTok(n) && n.Kind == SqlTokenKind.Word && Adjacent(0) && parameterNames.Contains(n.Raw);
        }

        /// <summary>
        /// Whether the word is the prefix of a string literal written right after it (<c>N'x'</c>, <c>X'1F'</c>, <c>B'01'</c>, <c>E'x'</c>, <c>_utf8'x'</c>) in this dialect
        /// (live, 2026-12-27; elsewhere <c>n'x'</c> is the name <c>n</c> with the alias <c>'x'</c>).
        /// </summary>
        private bool PrefixedString(SqlToken tk)
        {
            var v = tk.Value;
            if (v == "N") return ms ? tk.Raw == "N" : my || pg;
            if (v == "X") return my || pg || lite;
            if (v == "B") return my || pg;
            if (v == "E") return pg;
            if (!my || v.Length < 2 || v[0] != '_') return false;
            for (var i = 1; i < v.Length; i++)
            {
                var c = v[i];
                if (!((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9'))) return false;
            }
            return true;
        }

        /// <summary>Whether the word is a typed-literal type of the dialect (<c>date '2020-01-01'</c>): PostgreSQL all of them, MySQL <c>DATE</c>, <c>TIME</c>, <c>TIMESTAMP</c>, the others none.</summary>
        private bool TypedLiteralWord(string v) => pg ? TypedLiteralWords.Contains(v) : my && MysqlTypedLiterals.Contains(v);

        private Summary PrimaryWord(SqlToken tk)
        {
            var v = tk.Value;
            var next = At(1);
            // Prefixed strings: N'x', X'1F', B'01', _utf8mb4'x'
            if (next is { Kind: SqlTokenKind.Literal, Value: "S" } && Adjacent(0) && PrefixedString(tk))
            {
                p += 2;
                return Summary.Other;
            }
            // A word the engine can read as a column of that name stays a column here (a mask rule on that name applies); live per dialect
            if (ColumnWords[dialect].Contains(v) && !IsP(next, "(") && !(next is { Kind: SqlTokenKind.Literal, Value: "S" } && TypedLiteralWord(v)))
            {
                return NameOrCall();
            }
            switch (v)
            {
                case "NULL":
                case "TRUE":
                case "FALSE":
                case "UNKNOWN":
                    p++;
                    return Summary.Other;
                case "CASE":
                    return CaseExpression();
                case "EXISTS":
                    if (Punct("(", 1))
                    {
                        p += 2;
                        Enter();
                        if (!(Word("SELECT") || Word("WITH") || Word("VALUES"))) throw Fail("a subquery (SELECT ...) after EXISTS (");
                        WithClause("a subquery", () => QuerySub(true));
                        Leave();
                        ExpectPunct(")");
                        return Summary.Other;
                    }
                    break;
                case "GROUPING":
                    if (Word("SETS", 1) && Punct("(", 2))
                    {
                        p += 2;
                        return PrimaryPunct(Tok!);
                    }
                    break;
                case "ARRAY":
                    if (Punct("[", 1) && pg)
                    {
                        p += 2;
                        Enter();
                        ExprList("]");
                        Leave();
                        return Summary.Other;
                    }
                    break;
                case "INTERVAL":
                    // `INTERVAL '1 day'` is PostgreSQL's, `INTERVAL expr unit` MySQL's; SQL Server and SQLite have none (`interval 'x'` is a column and its alias)
                    if ((pg || my) && (next?.Kind == SqlTokenKind.Literal || (my && next is not null && !IsP(next, "(") && !IsP(next, ".") && !(next.Kind == SqlTokenKind.Punct))))
                    {
                        p++;
                        Enter();
                        try
                        {
                            Operand();
                        }
                        finally
                        {
                            Leave();
                        }
                        if (Tok is { Kind: SqlTokenKind.Word } unit && IntervalUnits.Contains(unit.Value))
                        {
                            p++;
                            if (Word("TO") && At(1) is { Kind: SqlTokenKind.Word } to && IntervalUnits.Contains(to.Value)) p += 2;
                        }
                        return Summary.Other;
                    }
                    break;
                default:
                    break;
            }
            // Typed literal: `date '2020-01-01'`
            if (next is { Kind: SqlTokenKind.Literal, Value: "S" } && !IsP(At(1), "("))
            {
                if (TypedLiteralWord(v))
                {
                    p += 2;
                    return Summary.Other;
                }
                if (pg && IsRegType(tk.Raw)) throw Fail($"no cast to {JsText.AsciiLower(tk.Raw)} (it resolves an object by name)");
            }
            if (IsP(next, "(") && !(structural.Contains(v) && !IsFunctionWord(v)))
            {
                return NameOrCall();
            }
            if (ConstantWords.Contains(v))
            {
                p++;
                return Summary.Other;
            }
            if (structural.Contains(v) && !alias.Contains(v))
            {
                throw Fail("an expression (a column name, a literal, a function call, CASE, EXISTS or a subquery)");
            }
            return NameOrCall();
        }

        /// <summary>Structural words that are functions too (<c>LEFT(x, 2)</c>, <c>REPLACE</c>, <c>IF</c>, <c>INSERT(...)</c>, <c>VALUES(col)</c>, <c>COALESCE</c>).</summary>
        private static bool IsFunctionWord(string v) =>
            v == "LEFT" || v == "RIGHT" || v == "INSERT" || v == "REPLACE" || v == "VALUES" || v == "IF" || v == "DEFAULT" || v == "USER" || v == "COALESCE" || v == "NULLIF" || v == "CONVERT" || v == "TRY_CONVERT" || v == "DATABASE" || v == "SCHEMA" || v == "ROW";

        private Summary CaseExpression()
        {
            p++;
            Enter();
            try
            {
                if (!Word("WHEN")) Expr();
                var whens = 0;
                while (Word("WHEN"))
                {
                    p++;
                    Expr();
                    ExpectWord("THEN");
                    Expr();
                    whens++;
                }
                if (whens == 0) throw Fail("WHEN after CASE");
                if (Word("ELSE"))
                {
                    p++;
                    Expr();
                }
                ExpectWord("END");
            }
            finally
            {
                Leave();
            }
            return Summary.Other;
        }

        /// <summary>A dotted name (column, table alias, schema) or a function call: <c>a</c>, <c>a.b</c>, <c>a.b.c</c>, <c>a.*</c>, <c>f(...)</c>, <c>s.f(...)</c>.</summary>
        private Summary NameOrCall()
        {
            var startAt = p;
            var parts = new List<SqlToken>();
            var first = Tok!;
            parts.Add(first);
            p++;
            var star = false;
            while (Punct("."))
            {
                var n = At(1);
                if (IsP(n, "*"))
                {
                    star = true;
                    p += 2;
                    break;
                }
                if (!IsNameTok(n)) throw Fail("a name after the dot");
                // A keyword that cannot be a name, written after a dot
                parts.Add(n!);
                p += 2;
                if (parts.Count > 4) throw Fail("a name of at most four parts", n);
            }
            if (star)
            {
                var fact = StarFactOf(startAt, $"{string.Join(".", parts.Select(x => x.Raw))}.*", false);
                // The qualifier of `alias.*`
                foreach (var q in parts) Qualifier(q);
                return new Summary(SummaryKind.Star, null, fact);
            }
            if (Punct("("))
            {
                // A function call: the parts are its (schema) qualifier and name
                var name = parts[^1];
                for (var i = 0; i < parts.Count - 1; i++) Qualifier(parts[i], startAt + i * 2);
                p++;
                var lname = JsText.AsciiLower(name.Raw);
                if (IsJsonFunction(lname)) json.Add(new JsonFact(startAt, $"{name.Raw}(...)"));
                CallArgs(lname);
                return Summary.Other;
            }
            var last = parts[^1];
            for (var i = 0; i < parts.Count - 1; i++) Qualifier(parts[i], startAt + i * 2);
            var mention = MentionOf(startAt + (parts.Count - 1) * 2, last.Raw, "column");
            if (parts.Count > 1)
            {
                mention.Qual = parts[^2].Raw;
                mention.Scope = scope;
            }
            if (parts.Count == 1) bareRefs.Add(new BareRef(first.Raw, startAt, scope));
            return new Summary(SummaryKind.Col, mention, null);
        }

        /// <summary>A name used before a dot: a table, alias or schema, or (not in scope) a masked column whose method or field is used.</summary>
        private void Qualifier(SqlToken tk, int? at = null) => qualifiers.Add(new BareRef(tk.Raw, at ?? p, scope));

        private Mention MentionOf(int at, string name, string? use)
        {
            var m = new Mention { Name = name, Plain = false, At = at, Clause = clause, Use = use };
            mentions.Add(m);
            return m;
        }

        /// <summary>After <c>(</c> of a function call: the arguments and what may follow the call.</summary>
        private void CallArgs(string name)
        {
            Enter();
            try
            {
                ArgList(name);
                // After the call: FILTER (WHERE ...), WITHIN GROUP (ORDER BY ...), OVER (...), IGNORE|RESPECT NULLS
                for (; ; )
                {
                    var tk = Tok;
                    if (tk is null || tk.Kind != SqlTokenKind.Word) break;
                    if (tk.Value == "FILTER" && Punct("(", 1) && Word("WHERE", 2))
                    {
                        p += 3;
                        WithClause("FILTER", () => Expr());
                        ExpectPunct(")");
                        continue;
                    }
                    if (tk.Value == "WITHIN" && Word("GROUP", 1) && Punct("(", 2))
                    {
                        p += 3;
                        ExpectWord("ORDER");
                        ExpectWord("BY");
                        WithClause("ORDER BY", () => OrderOrGroupList("ORDER BY", null, false));
                        ExpectPunct(")");
                        continue;
                    }
                    if (tk.Value == "OVER")
                    {
                        p++;
                        if (Punct("("))
                        {
                            p++;
                            WindowSpec();
                        }
                        else if (IsNameTok(Tok))
                        {
                            p++;
                        }
                        else
                        {
                            throw Fail("a window name or `(...)` after OVER");
                        }
                        continue;
                    }
                    if ((tk.Value == "IGNORE" || tk.Value == "RESPECT") && Word("NULLS", 1))
                    {
                        p += 2;
                        continue;
                    }
                    break;
                }
            }
            finally
            {
                Leave();
            }
        }

        private void ArgList(string fname)
        {
            if (Punct(")"))
            {
                p++;
                return;
            }
            // A subquery as the only argument: ARRAY(SELECT ...), EXISTS-like calls
            if (Word("SELECT") || Word("WITH"))
            {
                WithClause("a subquery", () => QuerySub());
                ExpectPunct(")");
                return;
            }
            if (Word("DISTINCT") || Word("ALL")) p++;
            if (fname == "trim" && (Word("BOTH") || Word("LEADING") || Word("TRAILING")) && !Punct(",", 1)) p++;
            var isCount = fname == "count" || fname == "count_big";
            for (; ; )
            {
                if (Punct("*"))
                {
                    if (!(isCount && Punct(")", 1))) throw Fail("an argument (`*` stands only inside COUNT(*))");
                    StarFactOf(p, "*", false, true);
                    p++;
                }
                else
                {
                    // Named arguments: `name => value`, `name := value`
                    var n = Tok;
                    if (n is not null && IsNameTok(n) && ((Punct("=", 1) && Punct(">", 2)) || (Punct(":", 1) && Punct("=", 2))) && Adjacent(1)) p += 3;
                    var summary = WithClause(ClauseOfCall(fname), () => Expr(false, fname == "position"));
                    if (summary.Kind == SummaryKind.Star && isCount)
                    {
                        // count(u.*): the star is exempt
                        summary.Star!.Exempt = true;
                    }
                    ArgTrailers();
                }
                if (Punct(","))
                {
                    p++;
                    continue;
                }
                break;
            }
            if (Word("ORDER") && Word("BY", 1))
            {
                p += 2;
                WithClause("ORDER BY", () => OrderOrGroupList("ORDER BY", null, false));
            }
            if (Word("SEPARATOR"))
            {
                p++;
                if (Tok?.Kind != SqlTokenKind.Literal) throw Fail("a string after SEPARATOR");
                p++;
            }
            if (Word("LIMIT") && my)
            {
                p++;
                Expr();
            }
            ExpectPunct(")");
        }

        private string ClauseOfCall(string fname) => clause == "the select list" ? "an expression in the select list" : clause;

        /// <summary>What may follow an argument: <c>AS type</c>, <c>FROM x</c>, <c>FOR x</c>, <c>IN x</c>, <c>PLACING x</c>, <c>USING name</c>, <c>IGNORE NULLS</c>.</summary>
        private void ArgTrailers()
        {
            for (; ; )
            {
                var tk = Tok;
                if (tk is null || tk.Kind != SqlTokenKind.Word) return;
                if (tk.Value == "AS")
                {
                    p++;
                    CastTypeInParentheses();
                }
                else if (tk.Value == "FROM" || tk.Value == "FOR" || tk.Value == "PLACING")
                {
                    p++;
                    Expr();
                }
                else if (tk.Value == "IN")
                {
                    p++;
                    Expr();
                }
                else if (tk.Value == "USING")
                {
                    p++;
                    if (!IsNameTok(Tok)) throw Fail("a character set name after USING");
                    p++;
                }
                else if ((tk.Value == "IGNORE" || tk.Value == "RESPECT") && Word("NULLS", 1))
                {
                    p += 2;
                }
                else
                {
                    return;
                }
            }
        }

        // ── Types ────────────────────────────────────────────────────

        /// <summary>The type after <c>::</c>: <c>name</c>, <c>schema.name</c>, <c>name(n, m)</c>, <c>name[]</c>, and the multi-word types.</summary>
        private void CastType()
        {
            var tk = Tok;
            if (tk is null || !IsNameTok(tk) || (tk.Kind == SqlTokenKind.Word && structural.Contains(tk.Value) && !alias.Contains(tk.Value) && tk.Value != "ROW")) throw Fail("a type name after `::`");
            if (IsRegType(tk.Raw)) throw Fail($"no cast to {JsText.AsciiLower(tk.Raw)} (it resolves an object by name)");
            var last = tk;
            p++;
            while (Punct(".") && IsNameTok(At(1)))
            {
                last = At(1)!;
                if (IsRegType(last.Raw)) throw Fail($"no cast to {JsText.AsciiLower(last.Raw)} (it resolves an object by name)");
                p += 2;
            }
            var v = last.Kind == SqlTokenKind.Word ? last.Value : string.Empty;
            // Multi-word types
            if (v == "DOUBLE" && Word("PRECISION")) p++;
            else if ((v == "CHARACTER" || v == "CHAR" || v == "BIT") && Word("VARYING")) p++;
            TypeArgs();
            if ((v == "TIMESTAMP" || v == "TIME") && (Word("WITH") || Word("WITHOUT")) && Word("TIME", 1) && Word("ZONE", 2))
            {
                p += 3;
            }
            while (pg && Punct("["))
            {
                p++;
                if (Tok?.Kind == SqlTokenKind.Literal) p++;
                ExpectPunct("]");
            }
        }

        private void TypeArgs()
        {
            if (!Punct("(")) return;
            p++;
            for (; ; )
            {
                var a = Tok;
                if (a?.Kind == SqlTokenKind.Literal || (a?.Kind == SqlTokenKind.Word && (a.Value == "MAX" || a.Value == "CHAR" || a.Value == "BYTE"))) p++;
                else throw Fail("a number in the type arguments");
                if (Punct(","))
                {
                    p++;
                    continue;
                }
                break;
            }
            ExpectPunct(")");
        }

        /// <summary>The type in <c>CAST(x AS type)</c>: words, optional arguments, up to <c>)</c> or <c>,</c>.</summary>
        private void CastTypeInParentheses()
        {
            var words = 0;
            for (; ; )
            {
                var tk = Tok;
                if (tk is null || IsP(tk, ")") || IsP(tk, ",")) break;
                if (tk.Kind == SqlTokenKind.Word || tk.Kind == SqlTokenKind.Ident)
                {
                    if (IsRegType(tk.Raw)) throw Fail($"no cast to {JsText.AsciiLower(tk.Raw)} (it resolves an object by name)");
                    p++;
                    while (Punct(".") && IsNameTok(At(1)))
                    {
                        if (IsRegType(At(1)!.Raw)) throw Fail($"no cast to {JsText.AsciiLower(At(1)!.Raw)} (it resolves an object by name)");
                        p += 2;
                    }
                    words++;
                    if (words > 8) throw Fail("a type name");
                    continue;
                }
                if (IsP(tk, "("))
                {
                    TypeArgs();
                    continue;
                }
                if (IsP(tk, "[") && pg)
                {
                    p++;
                    if (Tok?.Kind == SqlTokenKind.Literal) p++;
                    ExpectPunct("]");
                    continue;
                }
                throw Fail("a type name");
            }
            if (words == 0) throw Fail("a type name");
        }

        // ── Windows ──────────────────────────────────────────────────

        /// <summary><c>[name] [PARTITION BY ...] [ORDER BY ...] [ROWS|RANGE|GROUPS frame] )</c>: the open parenthesis is consumed.</summary>
        private void WindowSpec()
        {
            Enter();
            try
            {
                if (IsNameTok(Tok) && !Word("PARTITION") && !Word("ORDER") && !Word("ROWS") && !Word("RANGE") && !Word("GROUPS")) p++;
                if (Word("PARTITION") && Word("BY", 1))
                {
                    p += 2;
                    WithClause("PARTITION BY", () => ExprList0());
                }
                if (Word("ORDER") && Word("BY", 1))
                {
                    p += 2;
                    WithClause("ORDER BY", () => OrderOrGroupList("ORDER BY", null, false));
                }
                if (Word("ROWS") || Word("RANGE") || Word("GROUPS"))
                {
                    p++;
                    WithClause("a window frame", () =>
                    {
                        if (Word("BETWEEN"))
                        {
                            p++;
                            FrameBound();
                            ExpectWord("AND");
                            FrameBound();
                        }
                        else
                        {
                            FrameBound();
                        }
                        if (Word("EXCLUDE"))
                        {
                            p++;
                            if (Word("CURRENT")) p += 2;
                            else if (Word("NO")) p += 2;
                            else if (Word("GROUP") || Word("TIES")) p++;
                            else throw Fail("CURRENT ROW, GROUP, TIES or NO OTHERS");
                        }
                    });
                }
                ExpectPunct(")");
            }
            finally
            {
                Leave();
            }
        }

        private void ExprList0()
        {
            for (; ; )
            {
                Expr();
                if (Punct(","))
                {
                    p++;
                    continue;
                }
                break;
            }
        }

        private void FrameBound()
        {
            if (Word("UNBOUNDED") && (Word("PRECEDING", 1) || Word("FOLLOWING", 1)))
            {
                p += 2;
            }
            else if (Word("CURRENT") && Word("ROW", 1))
            {
                p += 2;
            }
            else
            {
                Expr();
                if (Word("PRECEDING") || Word("FOLLOWING")) p++;
                else throw Fail("PRECEDING or FOLLOWING");
            }
        }

        // ── Writes ───────────────────────────────────────────────────

        private void Target(GrammarScope sc)
        {
            var at = p;
            if (Word("ONLY")) throw Fail("a table name (ONLY is not followed)");
            var parts = TableName();
            RecordTable(parts, at, sc);
        }

        /// <summary><c>[AS] alias</c> of a write's target that is no SET, FROM, WHERE, USING or OUTPUT.</summary>
        private void TargetAlias(GrammarScope sc)
        {
            if (Word("AS"))
            {
                p++;
                if (!IsNameTok(Tok)) throw Fail("an alias after AS");
                sc.Rows.Add(RowKey(Tok!.Raw));
                NameMention(p, Tok!.Raw);
                p++;
                return;
            }
            var a = Tok;
            if (a is not null && IsAliasToken(a) && !(a.Kind == SqlTokenKind.Word && (a.Value == "SET" || a.Value == "WHERE" || a.Value == "FROM" || a.Value == "USING" || a.Value == "VALUES" || a.Value == "OUTPUT" || a.Value == "DEFAULT" || a.Value == "ON")))
            {
                sc.Rows.Add(RowKey(a.Raw));
                NameMention(p, a.Raw);
                p++;
            }
        }

        /// <summary>SQL Server's <c>TOP (n) [PERCENT]</c> after INSERT, UPDATE or DELETE.</summary>
        private void WriteTop()
        {
            if (!(ms && Word("TOP"))) return;
            p++;
            WithClause("TOP", () =>
            {
                if (Punct("("))
                {
                    p++;
                    Expr();
                    ExpectPunct(")");
                }
                else if (Tok?.Kind == SqlTokenKind.Literal)
                {
                    p++;
                }
                else
                {
                    throw Fail("a number or `(expression)` after TOP");
                }
            });
            if (Word("PERCENT")) p++;
        }

        private void Insert()
        {
            write = true;
            var sc = scope;
            p++;
            WriteTop();
            // INSERT OR REPLACE / IGNORE (SQLite, MySQL)
            if (Word("OR") && At(1)?.Kind == SqlTokenKind.Word) p += 2;
            if (Word("IGNORE") && my) p++;
            if (Word("INTO")) p++;
            else if (!ms) throw Fail("INTO after INSERT");
            Target(sc);
            if (Word("AS") && !ms) TargetAlias(sc);
            if (Punct("(") && !(Word("SELECT", 1) || Word("WITH", 1) || Punct("(", 1)))
            {
                // The column list (a name is a mention of the column, which a masked column is refused in)
                p++;
                WithClause("the INSERT column list", () =>
                {
                    for (; ; )
                    {
                        var n = Tok;
                        if (!IsNameTok(n)) throw Fail("a column name");
                        MentionOf(p, n!.Raw, "column");
                        p++;
                        if (Punct(".") && IsNameTok(At(1)))
                        {
                            mentions.RemoveAt(mentions.Count - 1);
                            MentionOf(p + 1, At(1)!.Raw, "column");
                            p += 2;
                        }
                        if (Punct(","))
                        {
                            p++;
                            continue;
                        }
                        break;
                    }
                });
                ExpectPunct(")");
            }
            if (Word("OUTPUT") && ms) OutputItems();
            if (Word("DEFAULT") && Word("VALUES", 1))
            {
                p += 2;
            }
            else if (Word("VALUES") || Word("SELECT") || Word("WITH") || Punct("("))
            {
                InsertSource();
            }
            else
            {
                throw Fail("VALUES, SELECT or DEFAULT VALUES");
            }
            // Upserts
            if (Word("ON"))
            {
                if (Word("CONFLICT", 1) && (pg || lite))
                {
                    p += 2;
                    if (Punct("("))
                    {
                        p++;
                        WithClause("ON CONFLICT", () => ExprList(")"));
                        if (Word("WHERE"))
                        {
                            p++;
                            WithClause("ON CONFLICT", () => Expr());
                        }
                    }
                    else if (Word("ON") && Word("CONSTRAINT", 1))
                    {
                        p += 3;
                    }
                    ExpectWord("DO");
                    if (Word("NOTHING")) p++;
                    else
                    {
                        ExpectWord("UPDATE");
                        ExpectWord("SET");
                        Assignments();
                        if (Word("WHERE"))
                        {
                            p++;
                            WithClause("WHERE", () => Expr());
                        }
                    }
                }
                else if (Word("DUPLICATE", 1) && Word("KEY", 2) && Word("UPDATE", 3) && my)
                {
                    p += 4;
                    Assignments();
                }
                else
                {
                    throw Fail("ON CONFLICT or ON DUPLICATE KEY UPDATE");
                }
            }
            if (Word("RETURNING") && !ms && !my) Returning();
        }

        private void InsertSource() => WithClause("the inserted rows", () => QuerySub());

        private void Returning()
        {
            p++;
            var info = new SelectInfo();
            // PostgreSQL 18: `old` and `new` are rows (the whole row before and after) in a RETURNING list: a bare use of either is a whole row
            var outer = scope;
            if (pg)
            {
                scope = new GrammarScope(outer);
                scope.Rows.Add("old");
                scope.Rows.Add("new");
            }
            try
            {
                WithClause("RETURNING", () => SelectItems(info, true, false, []));
            }
            finally
            {
                scope = outer;
            }
        }

        private void OutputItems()
        {
            p++;
            var info = new SelectInfo();
            WithClause("OUTPUT", () => SelectItems(info, true, false, ["FROM", "WHERE", "VALUES", "SELECT", "DEFAULT", "WITH"]));
            if (Word("INTO")) throw Fail("no OUTPUT ... INTO (it copies values into a table)");
        }

        private void Assignments()
        {
            WithClause("SET", () =>
            {
                for (; ; )
                {
                    if (Punct("("))
                    {
                        p++;
                        for (; ; )
                        {
                            if (!IsNameTok(Tok)) throw Fail("a column name");
                            MentionOf(p, Tok!.Raw, "column");
                            p++;
                            if (Punct(","))
                            {
                                p++;
                                continue;
                            }
                            break;
                        }
                        ExpectPunct(")");
                    }
                    else
                    {
                        // `col`, `alias.col`, `schema.alias.col`
                        if (!IsNameTok(Tok)) throw Fail("a column name before `=`");
                        var last = Tok!;
                        var at = p;
                        p++;
                        while (Punct(".") && IsNameTok(At(1)))
                        {
                            last = At(1)!;
                            at = p + 1;
                            p += 2;
                        }
                        MentionOf(at, last.Raw, "column");
                    }
                    if (!Punct("=")) throw Fail("`=` in an assignment");
                    p++;
                    Expr();
                    if (Punct(","))
                    {
                        p++;
                        continue;
                    }
                    break;
                }
            });
        }

        private void Update()
        {
            write = true;
            var sc = scope;
            p++;
            WriteTop();
            if (Word("OR") && At(1)?.Kind == SqlTokenKind.Word) p += 2;
            if (Word("IGNORE") && my) p++;
            if (my && (Word("LOW_PRIORITY") || Word("IGNORE"))) p++;
            // SQL Server: `UPDATE u SET ... FROM users u JOIN ...`: the target may be an alias of the FROM list, so it is recorded after that list is read
            (List<Patterns.SqlNamePart> Parts, int At)? deferred = ms ? DeferTarget() : null;
            if (deferred is null) Target(sc);
            TargetAlias(sc);
            var before = new HashSet<string>(sc.Rows, StringComparer.Ordinal);
            // MySQL: `UPDATE a JOIN b ON ... SET ...`
            while (my && JoinStarts()) Join(sc);
            ExpectWord("SET");
            Assignments();
            if (Word("OUTPUT") && ms) OutputItems();
            if (Word("FROM"))
            {
                p++;
                WithClause("FROM", () => FromList(sc));
            }
            if (deferred is not null)
            {
                // The target is an alias of the FROM list only when that list (not the target's own alias) introduced the name
                var key = deferred.Value.Parts.Count == 1 ? RowKey(deferred.Value.Parts[0].Text) : null;
                if (!(key is not null && sc.Rows.Contains(key) && !before.Contains(key))) RecordTable(deferred.Value.Parts, deferred.Value.At, sc);
            }
            if (Word("WHERE"))
            {
                p++;
                WithClause("WHERE", () => Expr());
            }
            QueryTail(null);
            if (Word("RETURNING") && !ms && !my) Returning();
        }

        /// <summary>SQL Server's UPDATE target, read but not recorded yet.</summary>
        private (List<Patterns.SqlNamePart> Parts, int At) DeferTarget()
        {
            var at = p;
            if (Word("ONLY")) throw Fail("a table name (ONLY is not followed)");
            var parts = TableName();
            return (parts, at);
        }

        private void Delete()
        {
            write = true;
            var sc = scope;
            p++;
            WriteTop();
            if (my && (Word("LOW_PRIORITY") || Word("QUICK") || Word("IGNORE"))) p++;
            // `DELETE a[, b] FROM list` (MySQL, SQL Server): the targets are tables or aliases of the FROM list
            if ((my || ms) && IsNameTok(Tok) && !Word("FROM") && (Word("FROM", 1) || Punct(",", 1)))
            {
                var targets = new List<SqlToken>();
                for (; ; )
                {
                    if (!IsNameTok(Tok)) throw Fail("a table or alias name");
                    targets.Add(Tok!);
                    p++;
                    if (Punct(",") && my)
                    {
                        p++;
                        continue;
                    }
                    break;
                }
                ExpectWord("FROM");
                WithClause("FROM", () => FromList(sc));
                foreach (var target in targets)
                {
                    if (!sc.Rows.Contains(RowKey(target.Raw))) throw Fail("a delete target that is a table or alias of the FROM list", target);
                }
                if (Word("WHERE"))
                {
                    p++;
                    WithClause("WHERE", () => Expr());
                }
                QueryTail(null);
                return;
            }
            if (Word("FROM")) p++;
            else if (!ms) throw Fail("FROM after DELETE");
            Target(sc);
            TargetAlias(sc);
            if (Word("OUTPUT") && ms) OutputItems();
            if (Word("USING") && (pg || my))
            {
                p++;
                WithClause("USING", () => FromList(sc));
            }
            else if (Word("FROM") && ms)
            {
                p++;
                WithClause("FROM", () => FromList(sc));
            }
            if (Word("WHERE"))
            {
                p++;
                WithClause("WHERE", () => Expr());
            }
            QueryTail(null);
            if (Word("RETURNING") && !ms && !my) Returning();
        }
    }
}
