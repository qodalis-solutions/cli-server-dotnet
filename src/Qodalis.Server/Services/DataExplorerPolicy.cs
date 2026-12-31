using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Services.DataExplorerPolicyParts;

namespace Qodalis.Server.Services;

/// <summary>
/// The data explorer policy: what stands between a query text from a signed-in user (permission <c>data:query</c>) and a
/// database. A read-only check per language, the objects a source allows (glob patterns over tables, collections, keys and
/// indices), the columns it masks or drops, the statements it may confirm. This class is the facade: the checks live by
/// responsibility in <c>DataExplorerPolicy/</c> (namespace <c>DataExplorerPolicyParts</c>), bottom to top:
/// <c>Patterns</c> (the linear wildcard matcher and the compiled patterns), <c>Limits</c> (the length bound, permissions, shared
/// messages), <c>SqlLists</c> (every keyword and function list, as data), <c>SqlLexer</c> (tokens and readings);
/// <c>SqlReadOnly</c>, <c>SqlObjects</c>, <c>SqlMasks</c>, <c>SqlStatements</c> (SQL), <c>MongoPolicy</c>, <c>ElasticsearchPolicy</c>,
/// <c>RedisPolicy</c>, <c>Results</c> (masking results, listings, schemas, name case); <c>Checks</c> (the checks by language).
/// </summary>
/// <remarks>
/// <para>What these checks cannot stop</para>
/// <para>
/// The checks read query text and every list they use is a denylist: it misses what extensions and later versions of a
/// database add. What they cannot see, they cannot stop:
/// </para>
/// <list type="bullet">
/// <item><description>Functions and procedures run code the checks cannot read. A user-defined function (also one in the <c>WHERE</c> of a write, which the confirmation count runs first) can read, write or call anything its owner can. Grant <c>EXECUTE</c> sparingly.</description></item>
/// <item><description>Views, synonyms, inheritance children, foreign tables, Elasticsearch aliases and field aliases read what they point at. Allow a view only if everything under it may be shown.</description></item>
/// <item><description>A bare SQL pattern (<c>orders</c>) matches that table in any schema, database or linked server (<c>otherdb.orders</c>, <c>srv.db.dbo.orders</c>). Use qualified patterns (<c>public.orders</c>) to pin one.</description></item>
/// <item><description>Filters on a masked field are allowed (SQL refuses them, Mongo and Elasticsearch do not): <c>find({email: /^a/})</c> and a <c>term</c> query tell, row by row, whether a value matches. Grant the field away if that matters.</description></item>
/// <item><description>Catalogs and listings show names: <c>SHOW TABLES</c>, <c>SHOW TRIGGERS</c> (with their bodies), <c>information_schema</c> where it is allowed, <c>GET /_cat/indices</c> on a source without <c>AllowedObjects</c>.</description></item>
/// <item><description>Superuser and administrator functions are not all listed (<c>pg_file_settings</c>, <c>pg_hba_file_rules</c>, <c>pg_replication_origin_create</c>, <c>OPTION (QUERYTRACEON)</c>, <c>EXECUTE AS</c> with IMPERSONATE). Never connect with an administrator account.</description></item>
/// <item><description>A mask in SQL works by the name of a result column: a table pattern such as <c>users.*</c> names no column of a result and masks nothing (use <c>AllowedObjects</c> to hide a table), and a mask on a writable source can be defeated by copying a column into another table with <c>INSERT ... SELECT</c>.</description></item>
/// <item><description>Writes on a writable source with <c>AllowedObjects</c> can reach other tables through <c>ON DELETE CASCADE</c>, triggers and <c>INSERT ... SELECT</c> into an allowed table followed by a read. Use <c>ReadOnly = true</c> (the default) for masked data.</description></item>
/// <item><description>"Read-only" is only as strong as the database makes it. On SQL Server it is a transaction that is rolled back, which does not undo <c>SHUTDOWN</c>, <c>KILL</c>, <c>DBCC</c>, <c>RECONFIGURE</c>, <c>BACKUP</c>, <c>RESTORE</c>, sequence steps or a <c>COMMIT</c> hidden in a text the checks missed; the other engines have the same kind of gap (DDL that commits, functions outside the transaction). The checks are best effort over text. Give the source a login that is only <c>db_datareader</c> (and <c>DENY</c> on what must stay hidden) on SQL Server, <c>SELECT</c> only elsewhere, when the data matters. Details of what the SQL checks read, and how, are in "How the SQL checks read a text" below.</description></item>
/// <item><description>Redis evaluates <c>KEYS</c> and <c>SCAN MATCH</c> patterns itself: a pattern of many <c>*</c> is slow on Redis before 7.0.9, and <c>KEYS</c> on a large database blocks Redis. Prefer <c>SCAN</c>.</description></item>
/// <item><description>A mask works by spelling: a database can read a different spelling, keyword or operator as the masked column (a collation that equates letters, a word that is both a keyword and a column name, PostgreSQL's <c>@</c> operator). The checks refuse every name with a non-ASCII character and read the words they know, but a column grant is the only certain mask.</description></item>
/// <item><description>Masking is a convenience, not protection, where it cannot follow the text. <c>Masking = DataExplorerMaskingMode.Results</c> never refuses query text: only a result column whose name is a rule is masked or dropped, so an alias or an expression returns the real value and a sort or filter on a masked column tells its order (<c>Masking = DataExplorerMaskingMode.Off</c> applies no rule). In <c>Strict</c>, PostgreSQL reads <c>u.quote_literal</c> as <c>quote_literal(u)</c>, a whole row as text: the checks refuse the names of the core functions that take a row, and cannot know a user-defined or extension function that does. Every function list (outside the transaction, query text, whole rows) is a deny-list that cannot be complete: the read-only transaction and the database account are the real protection.</description></item>
/// </list>
/// <para>Give the source a database account that cannot read or change what must be protected.</para>
/// </remarks>
public static class DataExplorerPolicy
{
    /// <summary>The value that replaces a masked column.</summary>
    public const string Mask = Results.Mask;

    /// <summary>
    /// The longest query text the policy reads, in characters. A longer text is refused outright (<see cref="QueryLengthError"/>),
    /// so no check can be driven with megabytes.
    /// </summary>
    public const int MaxQueryLength = Limits.MaxQueryLength;

    /// <summary>The words of a SQL dialect that a message names; the lists and readings the tests read.</summary>
    internal static SqlReading SqlReadingFor(DataExplorerDialect? dialect) => SqlLexer.ReadingFor(dialect);

    /// <summary>The readings a query is checked under, in order.</summary>
    internal static SqlReading[] SqlReadings => SqlLexer.Readings;

    /// <summary>Splits SQL into tokens under one reading.</summary>
    internal static List<SqlToken> TokenizeSql(string sql, SqlReading? reading = null) => SqlLexer.Tokenize(sql, reading);

    /// <summary>
    /// Whether a T-SQL word starts a statement or continues one with a set operator: the words of the classifier's own lists (the T-SQL
    /// statement words, the write words and the control-flow words, reserved or not) plus <c>SELECT</c>, <c>WITH</c>, <c>FETCH</c> and the set operators. One list, so a
    /// word the classifier reads as a statement can never be let through by a check that reads a text as one plain <c>SELECT</c>.
    /// </summary>
    internal static bool IsTsqlStatementStarter(string word) =>
        SqlLists.SqlTsqlStatementStarts.Contains(word) || SqlLists.SqlTsqlContextualWords.Contains(word) || SqlLists.SqlTsqlFlowReserved.Contains(word)
        || SqlLists.SqlTsqlWriteWords.Contains(word) || SqlLists.SqlWriteWords.Contains(word) || SqlLists.SqlTsqlFlowWords.Contains(word)
        || word is "SELECT" or "WITH" or "FETCH" or "UNION" or "EXCEPT" or "INTERSECT";

    /// <summary>Whether a write word that is also a function name (<c>REPLACE(...)</c>, <c>INSERT(...)</c>) is called here.</summary>
    internal static bool IsFunctionWord(string word) => SqlLists.SqlFunctionWords.Contains(word);

    // ── Glob patterns ───────────────────────────────────────────────

    private static readonly ConcurrentDictionary<string, Regex> GlobCache = new();

    /// <summary>
    /// A glob (<c>*</c> matches anything) as a case-insensitive regular expression. Kept for callers outside the policy; the
    /// policy itself matches with a linear matcher and never builds a regular expression from request text.
    /// </summary>
    public static Regex GlobToRegex(string pattern) =>
        GlobCache.GetOrAdd(pattern, p =>
            new Regex("^" + Regex.Escape(p).Replace("\\*", ".*") + "$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline | RegexOptions.NonBacktracking));

    /// <summary>Whether <paramref name="name"/> matches one of the glob <paramref name="patterns"/> (case-insensitive, linear time).</summary>
    public static bool MatchesAny(string name, IReadOnlyCollection<string>? patterns) => Patterns.MatchesAny(name, patterns);

    /// <summary>The masking mode a source runs in (<c>Strict</c> unless set).</summary>
    internal static DataExplorerMaskingMode MaskingModeOf(DataExplorerProviderOptions options) => Patterns.MaskingModeOf(options);

    /// <summary>Whether the query-text checks of masks and drops run (only in <c>Strict</c> masking).</summary>
    internal static bool MaskTextChecksOn(DataExplorerProviderOptions options) => Patterns.MaskTextChecksOn(options);

    /// <summary>The mask and drop rules that apply to a result: none when the masking mode is <c>Off</c>.</summary>
    internal static (IReadOnlyCollection<string> MaskColumns, IReadOnlyCollection<string> DropColumns) RuleColumns(DataExplorerProviderOptions options) => Patterns.RuleColumns(options);

    /// <summary>Whether the source masks a column: the rule the rows of a result use (see <c>ApplyColumnPolicy</c>), also for a qualified pattern (<c>emp.salary</c>, <c>*.salary</c>).</summary>
    internal static bool IsColumnMasked(DataExplorerProviderOptions options, string name) => Results.ColumnHit(Patterns.ColumnPatternsOf(options).Mask, options, name);

    /// <summary>Whether the source drops a column: the rule the rows of a result use.</summary>
    internal static bool IsColumnDropped(DataExplorerProviderOptions options, string name) => Results.ColumnHit(Patterns.ColumnPatternsOf(options).Drop, options, name);

    // ── Permissions and limits ──────────────────────────────────────

    /// <summary>The permissions of <paramref name="permissions"/> the caller lacks (none on an open server).</summary>
    public static List<string> MissingPermissions(IReadOnlyCollection<string>? permissions, DataExplorerCaller? caller) =>
        Limits.MissingPermissions(permissions, caller);

    /// <summary>Whether the caller may use the source.</summary>
    public static bool CanUseSource(DataExplorerProviderOptions options, DataExplorerCaller? caller) => Limits.CanUseSource(options, caller);

    /// <summary>Whether the caller may export results of the source (advisory).</summary>
    public static bool CanExport(DataExplorerProviderOptions options, DataExplorerCaller? caller) => Limits.CanExport(options, caller);

    /// <summary>Whether a source only reads (<c>ReadOnly</c> defaults to true).</summary>
    public static bool IsReadOnly(DataExplorerProviderOptions options) => Limits.IsReadOnly(options);

    /// <summary>
    /// Why a query text is refused for its length, or <c>null</c>: "The query is longer than 100,000 characters". The executor
    /// calls it before anything else; every check also answers with it (or with the safe value of its kind) for a longer text.
    /// </summary>
    public static string? QueryLengthError(string? query) => Limits.QueryLengthError(query);

    /// <summary>The message of a masked column that is selected other than by its own name.</summary>
    public static string MaskedColumnMessage(string name) => Limits.MaskedColumnMessage(name);

    // ── Read-only, outside access, restricted ───────────────────────

    /// <summary>
    /// Why a statement reaches outside the database or the transaction, or null (also for a language that is not SQL; a Mongo
    /// text is refused for <c>$out</c>, <c>$merge</c> and server-side JavaScript). What a read-only source must refuse whatever its
    /// provider does: functions that read or write files, large objects or the server, that act on another connection or
    /// server, that change a session setting, a sequence or a lock, that stop a backend or reload the server, that hold the
    /// connection (<c>pg_sleep</c>, <c>SLEEP</c>, <c>WAITFOR</c>), <c>INTO OUTFILE</c>, and the SQL Server statements that do not run in
    /// a transaction. The executor calls it for each statement of a read-only source, also when the provider only reads.
    /// </summary>
    /// <param name="language">The source's language.</param>
    /// <param name="statement">One statement (or a whole text).</param>
    /// <param name="dialect">The source's dialect when known: SQL Server's words are refused for SQL Server and when it is not known, <c>USE</c> and <c>KILL</c> also for MySQL, none for PostgreSQL and SQLite.</param>
    public static string? OutsideAccessError(DataExplorerLanguage language, string statement, DataExplorerDialect? dialect = null) =>
        Checks.OutsideAccessError(language, statement, dialect);

    /// <summary>
    /// Why a statement is refused on a source that has <c>AllowedObjects</c>, <c>MaskColumns</c> or <c>DropColumns</c>: it runs query
    /// text or names objects as strings, which the object and column checks cannot read. SQL: the functions that run text, the
    /// procedures <c>sp_executesql</c>, <c>xp_*</c>, ..., <c>EXEC</c>/<c>EXECUTE</c> in every form, and as statements <c>DO</c>, <c>CALL</c>,
    /// <c>PREPARE</c>, <c>DEALLOCATE</c> and <c>CREATE</c>/<c>ALTER</c> of a routine. Mongo: server-side JavaScript. Other languages: null.
    /// </summary>
    /// <param name="language">The source's language.</param>
    /// <param name="statement">One statement (or a whole text).</param>
    /// <param name="dialect">The source's dialect when known; every reading is checked whatever it is.</param>
    public static string? QueryTextFunctionError(DataExplorerLanguage language, string statement, DataExplorerDialect? dialect = null) =>
        Checks.QueryTextFunctionError(language, statement, dialect);

    /// <summary>
    /// Why a query is refused under <c>MaskColumns</c>/<c>DropColumns</c> (before it runs). SQL: it names a masked or dropped column
    /// other than as a plain item of the select list (<c>SELECT email AS e</c>, <c>upper(email)</c>, <c>WHERE email = ...</c>), uses a whole
    /// row as a value, escapes a name, runs query text or reads a statistics catalog. Mongo and Elasticsearch: it reads a masked
    /// field under another name.
    /// </summary>
    public static string? MaskedColumnError(DataExplorerProviderOptions options, string query) => Checks.MaskedColumnError(options, query);

    /// <summary>
    /// <see cref="MaskedColumnError(DataExplorerProviderOptions, string)"/> with the columns of the source's visible schema (as <see cref="Patterns"/> folds them: <c>JsText.FoldName</c>):
    /// on PostgreSQL <c>&lt;row&gt;.&lt;name&gt;</c> is then refused when <c>name</c> is no known column (functional notation, the whole row as text), instead of when it is one of the known row functions.
    /// </summary>
    public static string? MaskedColumnError(DataExplorerProviderOptions options, string query, IReadOnlySet<string>? knownColumns) => Checks.MaskedColumnError(options, query, knownColumns);

    /// <summary>
    /// <see cref="MaskedColumnError(DataExplorerProviderOptions, string, IReadOnlySet{string}?)"/> for a request that carries parameters: <paramref name="parameterNames"/> are their names. On PostgreSQL
    /// the binder rewrites <c>@name</c> to <c>$n</c> for exactly these names, so only they are parameters; any other <c>@name</c> is the prefix operator <c>@</c> (absolute value) and a column.
    /// </summary>
    public static string? MaskedColumnError(DataExplorerProviderOptions options, string query, IReadOnlySet<string>? knownColumns, IReadOnlySet<string>? parameterNames) => Checks.MaskedColumnError(options, query, knownColumns, parameterNames);

    /// <summary>
    /// Why a result is withheld: a masked or dropped column the query selects is missing from the result's columns (it came
    /// back under another name, e.g. SQL Server <c>FOR JSON</c>). <paramref name="columns"/> are the result's columns before masking.
    /// </summary>
    public static string? MaskedResultError(DataExplorerProviderOptions options, string query, IReadOnlyCollection<string>? columns) =>
        Checks.MaskedResultError(options, query, columns);

    /// <summary><see cref="MaskedResultError(DataExplorerProviderOptions, string, IReadOnlyCollection{string}?)"/> for a request that carries parameters (see <see cref="MaskedColumnError(DataExplorerProviderOptions, string, IReadOnlySet{string}?, IReadOnlySet{string}?)"/>).</summary>
    public static string? MaskedResultError(DataExplorerProviderOptions options, string query, IReadOnlyCollection<string>? columns, IReadOnlySet<string>? parameterNames) =>
        Checks.MaskedResultError(options, query, columns, parameterNames);

    /// <summary>
    /// Why a read-only source refuses the query, or null when it only reads. SQL: one statement that starts with a read, holds no
    /// write word, and passes <see cref="OutsideAccessError"/>. Mongo: the read operations, no <c>$out</c>/<c>$merge</c>, no server-side
    /// JavaScript. Redis: the read commands. Elasticsearch: reads, by the percent-decoded path.
    /// </summary>
    public static string? ReadOnlyError(DataExplorerLanguage language, string query) => Checks.ReadOnlyError(language, query, null);

    /// <summary>
    /// <see cref="ReadOnlyError(DataExplorerLanguage, string)"/> for a source whose SQL dialect is known: the SQL Server words
    /// (<c>USE</c>, <c>KILL</c>, <c>BACKUP</c>, ...) are refused for SQL Server and when it is not known, <c>USE</c> and <c>KILL</c> also for
    /// MySQL, none for PostgreSQL and SQLite.
    /// </summary>
    public static string? ReadOnlyError(DataExplorerLanguage language, string query, DataExplorerDialect? dialect) =>
        Checks.ReadOnlyError(language, query, dialect);

    /// <summary>
    /// Why a query's text cannot be read at all, for a language the policy reads itself (Mongo); null when it parses or the policy has
    /// no reader for the language. A text that cannot be read is no write: the read-only check does not answer it <c>read_only</c>.
    /// The message is the Mongo provider's own.
    /// </summary>
    public static string? QueryParseError(DataExplorerLanguage language, string query) => Checks.QueryParseError(language, query);

    // ── Objects ─────────────────────────────────────────────────────

    /// <summary>The tables a SQL query names (after FROM, JOIN, INTO, UPDATE, TABLE and the targets of the statements that write, lock, grant on, drop, truncate or rename), without the CTE names it defines.</summary>
    public static List<string> SqlObjects(string query) => DataExplorerPolicyParts.SqlObjects.Of(query);

    /// <summary><see cref="SqlObjects(string)"/> for a source whose SQL dialect is known: a table a CTE reads inside its own body (no <c>RECURSIVE</c>) is the CTE's recursion on SQL Server and SQLite, and the real table on the others.</summary>
    public static List<string> SqlObjects(string query, DataExplorerDialect? dialect) => DataExplorerPolicyParts.SqlObjects.Of(query, null, dialect);

    /// <summary>The objects a query names, by language; null when they cannot be told (then refused under <c>AllowedObjects</c>).</summary>
    public static List<string>? QueryObjects(DataExplorerLanguage language, string query) => Checks.QueryObjects(language, query);

    /// <summary>
    /// Whether an object name is allowed: a pattern with a dot matches the qualified name, one without matches the last part
    /// (a table in any schema). Redis key patterns and Elasticsearch index patterns in the query are matched as written
    /// (<c>rates:*</c> is allowed by <c>rates:*</c>, <c>*</c> is not).
    /// </summary>
    public static bool IsObjectAllowed(string name, IReadOnlyCollection<string> patterns) => Patterns.IsObjectAllowed(name, patterns);

    /// <summary>
    /// <see cref="IsObjectAllowed(string, IReadOnlyCollection{string})"/> for a language: SQL names match case-insensitively and a
    /// pattern without a dot matches the last part; every other language matches the whole name, case-sensitively.
    /// </summary>
    public static bool IsObjectAllowed(string name, IReadOnlyCollection<string> patterns, DataExplorerLanguage? language) =>
        Patterns.IsObjectAllowed(name, patterns, language);

    /// <summary>Whether an object of the source may be shown (the objects listing, the schema): the rule queries are checked by, plus <c>&lt;namespace&gt;.&lt;label&gt;</c> for a bare name.</summary>
    public static bool ObjectAllowed(DataExplorerObject obj, DataExplorerProviderOptions options) =>
        Results.ObjectAllowed(obj, options.AllowedObjects, options.Language);

    /// <summary>Why the query is refused under <c>AllowedObjects</c>, or null.</summary>
    public static string? ObjectsError(DataExplorerProviderOptions options, string query) => Checks.ObjectsError(options, query);

    /// <summary><see cref="ObjectsError(DataExplorerProviderOptions, string)"/> for a request that carries parameters (see <see cref="MaskedColumnError(DataExplorerProviderOptions, string, IReadOnlySet{string}?, IReadOnlySet{string}?)"/>).</summary>
    public static string? ObjectsError(DataExplorerProviderOptions options, string query, IReadOnlySet<string>? parameterNames) => Checks.ObjectsError(options, query, parameterNames);

    /// <summary>
    /// The collections a parsed Mongo query touches: its own, and for <c>aggregate</c> every collection a stage reads or writes,
    /// found by walking the parsed pipeline. An error when a stage has a shape the policy cannot read.
    /// </summary>
    /// <param name="query">The parsed query (<see cref="MongoQueryParser.Parse"/>).</param>
    /// <returns>The collection names (the query's own first), or the error text.</returns>
    public static (List<string>? Collections, string? Error) MongoQueryCollections(MongoQuery query)
    {
        var found = MongoPolicy.QueryCollections(query);
        return (found.Collections, found.Error);
    }

    /// <summary>The operators that run JavaScript on the server (<c>$where</c>, <c>$function</c>, <c>$accumulator</c>).</summary>
    public static IReadOnlyList<string> MongoServerScriptOperators => MongoPolicy.ServerScriptOperators;

    // ── Statements ──────────────────────────────────────────────────

    /// <summary>
    /// Splits a SQL batch at the <c>;</c> that are outside strings, quoted identifiers, comments and (Postgres) dollar quotes,
    /// under the one reading of <paramref name="dialect"/>. Statements are trimmed, keep their own comments and never include the
    /// <c>;</c>; empty ones and ones holding only comments are dropped. A routine body, a T-SQL block and a statement without a
    /// <c>;</c> between (SQL Server) stay one element. A text over <see cref="MaxQueryLength"/> stays one statement.
    /// </summary>
    public static List<string> SplitSqlStatements(string query, DataExplorerDialect? dialect = null) => SqlStatements.Split(query, dialect);

    /// <summary>
    /// What one statement does, by language. SQL: the first keyword after comments and a <c>WITH</c> prefix; a statement that reads
    /// but holds a write word, or calls a function that acts outside the transaction, is other-write; <c>SELECT ... INTO</c> is
    /// ddl. A piece that holds several statements, a routine or a T-SQL block is the most severe kind of anything in it.
    /// Mongo: by operation. Redis and Elasticsearch: read when the read-only check accepts it, else other-write.
    /// </summary>
    public static DataExplorerStatementKind StatementKind(DataExplorerLanguage language, string statement) => Checks.StatementKind(language, statement, null);

    /// <summary>
    /// <see cref="StatementKind(DataExplorerLanguage, string)"/> for a source of a known <paramref name="dialect"/>: only what that
    /// database can run counts as a statement, so the T-SQL rules (a statement after a read with no <c>;</c>) apply to SQL Server or an
    /// unknown dialect only, and <c>SELECT 1 open</c> on PostgreSQL, MySQL or SQLite is a read.
    /// </summary>
    public static DataExplorerStatementKind StatementKind(DataExplorerLanguage language, string statement, DataExplorerDialect? dialect) => Checks.StatementKind(language, statement, dialect);

    /// <summary>
    /// Whether one statement that writes cannot be undone, or cannot be told to: SQL <c>DROP</c>, <c>TRUNCATE</c>, <c>ALTER ... DROP</c>, <c>MERGE</c>, a
    /// <c>DELETE</c> or <c>UPDATE</c> with no condition of its own, several statements or a hidden one; Mongo <c>deleteMany</c> / <c>updateMany</c> (any
    /// <c>delete*</c> / <c>update*</c> but the <c>One</c> forms) with an empty or missing filter, and a text the reader refuses. Read by the lexer under every
    /// reading of the <paramref name="dialect"/> (none: all). Other languages: false.
    /// </summary>
    public static bool StatementIrreversible(DataExplorerLanguage language, string statement, DataExplorerDialect? dialect = null) =>
        Checks.StatementIrreversible(language, statement, dialect);

    /// <summary>
    /// The count that tells what a write touches, or null when it cannot be told safely. The caller must run the full policy on
    /// the original statement before asking for the estimate, and run the count query through the same policy. SQL: exactly
    /// <c>UPDATE &lt;one table&gt; SET ... [WHERE ...]</c> or <c>DELETE FROM &lt;one table&gt; [WHERE ...]</c>: <c>SELECT COUNT(*) FROM &lt;table&gt;
    /// [WHERE (&lt;the same condition&gt;)]</c>. Mongo <c>updateOne</c>, <c>updateMany</c>, <c>deleteOne</c>, <c>deleteMany</c>: <c>countDocuments</c> of the filter.
    /// </summary>
    public static DataExplorerWriteEstimate? WriteEstimateQuery(DataExplorerLanguage language, string statement, DataExplorerDialect? dialect = null) =>
        Checks.WriteEstimateQuery(language, statement, dialect);

    // ── Results and schemas ─────────────────────────────────────────

    /// <summary>Masks and drops columns (<c>MaskColumns</c>, <c>DropColumns</c>) in a result, in place; returns it.</summary>
    public static DataExplorerResult ApplyColumnPolicy(DataExplorerResult result, DataExplorerProviderOptions options) => Results.ApplyColumnPolicy(result, options);

    /// <summary>
    /// For an error saying a table or column does not exist (PostgreSQL folds unquoted names to lower case): the hint naming the
    /// same name with its capitals, from the schema as the source shows it (<see cref="FilterSchema"/>), so a hidden table or
    /// dropped column is never named. Null when nothing matches.
    /// </summary>
    public static string? NameCaseHint(string error, DataExplorerSchemaResult? schema) => Results.NameCaseHint(error, schema);

    /// <summary>ANSI quoting of a name: <c>"Users"</c> (the default of <see cref="IDataExplorerProvider.QuoteName"/>).</summary>
    public static string AnsiQuoteName(string name) => Results.AnsiQuoteName(name);

    /// <summary>
    /// The query with the name an error says does not exist written as the schema spells it and quoted by <paramref name="quote"/>,
    /// so <c>select * from Users</c> runs as <c>select * from "Users"</c>; null when the error names no such table or column.
    /// </summary>
    public static string? FixNameCase(string query, string error, DataExplorerSchemaResult? schema, Func<string, string> quote) =>
        Results.FixNameCase(query, error, schema, quote);

    /// <summary>The schema as the source shows it: allowed tables only, without dropped columns (a copy).</summary>
    public static DataExplorerSchemaResult FilterSchema(DataExplorerSchemaResult schema, DataExplorerProviderOptions options) => Results.FilterSchema(schema, options);

    /// <summary><c>show collections</c> (MongoDB) lists only the allowed collections.</summary>
    public static DataExplorerResult FilterListing(DataExplorerResult result, DataExplorerProviderOptions options, string query) => Results.FilterListing(result, options, query);

    // ── Lists (the tests and the providers read them) ───────────────

    /// <summary>PostgreSQL functions that run the query text they are given, or read an object by a name written as a string.</summary>
    public static IReadOnlyList<string> SqlQueryTextFunctionsPostgres => SqlLists.SqlQueryTextFunctionsPostgres;

    /// <summary>The PostgreSQL <c>dblink</c> family.</summary>
    public static IReadOnlyList<string> SqlDblinkFunctions => SqlLists.SqlDblinkFunctions;

    /// <summary>SQL Server functions that run query text on a linked server, an OLE DB source or an XML handle.</summary>
    public static IReadOnlyList<string> SqlQueryTextFunctionsMssql => SqlLists.SqlQueryTextFunctionsMssql;

    /// <summary>The SQL Server procedures that run a string or a cursor over a string, and the OLE automation ones.</summary>
    public static IReadOnlyList<string> SqlQueryTextProceduresMssql => SqlLists.SqlQueryTextProceduresMssql;

    /// <summary>PostgreSQL functions that read or write files, large objects and the server itself, and hold a connection.</summary>
    public static IReadOnlyList<string> SqlOutsideFunctionsPostgres => SqlLists.SqlOutsideFunctionsPostgres;

    /// <summary>MySQL functions that read a file of the host, run a command of the host, or hold a connection.</summary>
    public static IReadOnlyList<string> SqlOutsideFunctionsMysql => SqlLists.SqlOutsideFunctionsMysql;

    /// <summary>SQLite functions that load code or read and write files and directories of the host.</summary>
    public static IReadOnlyList<string> SqlOutsideFunctionsSqlite => SqlLists.SqlOutsideFunctionsSqlite;

    /// <summary>Functions with a side effect that is not a table write.</summary>
    public static IReadOnlyList<string> SqlSideEffectFunctions => SqlLists.SqlSideEffectFunctions;
}
