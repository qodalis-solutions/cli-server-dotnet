using System.Text.Json.Nodes;
using System.Text.Json;
using Qodalis.Server.Abstractions.DataExplorer;
using static Qodalis.Server.Services.DataExplorerPolicyParts.SqlLexer;

namespace Qodalis.Server.Services.DataExplorerPolicyParts;

/// <summary>The objects a query names, or why they cannot be told.</summary>
/// <param name="Objects">The objects, or <c>null</c> with <paramref name="Error"/>.</param>
/// <param name="Error">The error text of a shape the policy cannot read.</param>
internal sealed record ObjectsOrError(List<string>? Objects, string? Error);

/// <summary>The checks by language: what the executor calls per statement.</summary>
internal static class Checks
{
    internal static string LanguageName(DataExplorerLanguage language) => JsonNamingPolicy.CamelCase.ConvertName(language.ToString());

    /// <summary>
    /// Why a SQL statement reaches outside the database or the transaction, or null (also for a language that is not SQL; a
    /// Mongo text is refused for <c>$out</c>, <c>$merge</c> and server-side JavaScript).
    /// </summary>
    internal static string? OutsideAccessError(DataExplorerLanguage language, string statement, DataExplorerDialect? dialect = null)
    {
        var tooLong = Limits.QueryLengthError(statement);
        if (tooLong is not null) return tooLong;
        switch (language)
        {
            case DataExplorerLanguage.Sql:
                return SqlReadOnly.OutsideAccessIn(TokenSetsOf(statement), statement, dialect);
            case DataExplorerLanguage.Shell:
            case DataExplorerLanguage.Json:
                return MongoPolicy.OutsideError(statement);
            default:
                return null;
        }
    }

    /// <summary>
    /// Why a statement is refused on a source that has <c>AllowedObjects</c>, <c>MaskColumns</c> or <c>DropColumns</c>: it runs
    /// query text or names objects as strings, which the object and column checks cannot read. Every reading is checked
    /// whatever the <paramref name="dialect"/> is (a quote or comment one dialect skips cannot hide a statement another runs); for SQL Server and when it is not known
    /// <c>EXEC</c> is refused in every form (reserved there), and a character no database of the dialect reads the same way is refused.
    /// </summary>
    internal static string? QueryTextFunctionError(DataExplorerLanguage language, string statement, DataExplorerDialect? dialect = null) =>
        Limits.QueryLengthError(statement) ?? RestrictedQueryError(language, statement, null, dialect);

    /// <summary>
    /// Why a query is refused under <c>MaskColumns</c>/<c>DropColumns</c> (before it runs). SQL: it names a masked or dropped column
    /// other than as a plain item of the select list, uses a whole row as a value, escapes a name, runs query text or reads a
    /// statistics catalog. Mongo and Elasticsearch: it reads a masked field under another name.
    /// </summary>
    internal static string? MaskedColumnError(DataExplorerProviderOptions options, string query, IReadOnlySet<string>? knownColumns = null, IReadOnlySet<string>? parameterNames = null)
    {
        var tooLong = Limits.QueryLengthError(query);
        if (tooLong is not null) return tooLong;
        // Masking `results` and `off` never refuse query text: the rules apply to the result columns only
        if (!Patterns.MaskTextChecksOn(options)) return null;
        List<SqlToken>[]? tokenSets = null;
        if (options.MaskColumns.Count > 0 || options.DropColumns.Count > 0)
        {
            // The masked scan words this one for masks
            if (options.Language == DataExplorerLanguage.Sql)
            {
                if (HasUnicodeIdentifier(query)) return Limits.UnicodeIdentifierMessage;
                tokenSets = TokenSetsOf(query);
            }
            var restricted = RestrictedQueryError(options.Language, query, tokenSets, options.Dialect);
            if (restricted is not null) return restricted;
            var statistics = options.Language == DataExplorerLanguage.Sql ? SqlMasks.StatisticsError(tokenSets!) : null;
            if (statistics is not null) return statistics;
            if (options.Language == DataExplorerLanguage.Sql)
            {
                // A name the checks cannot compare (non-ASCII, longer than the engine keeps) is refused before anything else is read
                var unreadable = SqlRestricted.IdentifierNameError(options, query, parameterNames);
                if (unreadable is not null) return unreadable;
                // A text the grammar models is accepted only when it parses completely (see SqlRestricted); any other statement is refused when it holds a query
                var checkedMask = SqlRestricted.MaskCheck(options, query, knownColumns, parameterNames);
                if (checkedMask is not null) return checkedMask.Error;
                var unmodelled = SqlRestricted.UnmodelledStatementError(query, options.Dialect, tokenSets!);
                if (unmodelled is not null) return unmodelled;
            }
            var unfollowable = options.Language == DataExplorerLanguage.Sql ? SqlObjects.Unfollowable(tokenSets!) : null;
            if (unfollowable is not null) return unfollowable;
            var renamed = MaskedFieldError(options, query);
            if (renamed is not null) return renamed;
        }
        var scan = SqlMasks.MaskedScan(options, query, tokenSets, knownColumns, parameterNames);
        if (scan.Refused is not null) return scan.Refused;
        // The shapes that rename or copy a masked column without naming it (alias lists, `*` in a set operation or a subquery, FOR XML, SELECT INTO)
        var structure = tokenSets is not null && options.Language == DataExplorerLanguage.Sql ? SqlMasks.MaskStructureError(tokenSets) : null;
        if (structure is not null) return structure;
        var named = scan.References.FirstOrDefault(r => !r.Plain);
        return named is not null ? Limits.MaskedColumnMessage(named.Name) : null;
    }

    /// <summary>
    /// Why a result is withheld: a masked or dropped column the query selects is missing from the result's columns (it came
    /// back under another name, e.g. SQL Server <c>FOR JSON</c>). <paramref name="columns"/> are the result's columns before masking.
    /// </summary>
    internal static string? MaskedResultError(DataExplorerProviderOptions options, string query, IReadOnlyCollection<string>? columns, IReadOnlySet<string>? parameterNames = null)
    {
        var tooLong = Limits.QueryLengthError(query);
        if (tooLong is not null) return tooLong;
        if (!Patterns.MaskTextChecksOn(options)) return null;
        // The same comparison as the mask itself (JsText.FoldName): a spelling that folds to a masked column is masked in the result too
        var names = new HashSet<string>((columns ?? []).Select(c => JsText.FoldName(c)), StringComparer.Ordinal);
        var missing = SqlMasks.MaskedScan(options, query, null, null, parameterNames).References.FirstOrDefault(r => !names.Contains(JsText.FoldName(r.Name)));
        return missing is not null ? Limits.MaskedColumnMessage(missing.Name) : null;
    }

    /// <summary>The refusals for a masked field read under another name, by language (Mongo and Elasticsearch).</summary>
    internal static string? MaskedFieldError(DataExplorerProviderOptions options, string query) => options.Language switch
    {
        DataExplorerLanguage.Shell or DataExplorerLanguage.Json => MongoPolicy.MaskError(options, query),
        DataExplorerLanguage.Elasticsearch => ElasticsearchPolicy.MaskError(options, query),
        _ => null,
    };

    // ── Checks ──────────────────────────────────────────────────────

    /// <summary>
    /// Why a read-only source refuses the query, or null when it only reads. SQL: one statement that starts with a read, holds
    /// no write word, and passes <see cref="OutsideAccessError"/>. Mongo: the read operations, no <c>$out</c>/<c>$merge</c>, no
    /// server-side JavaScript. Redis: the read commands. Elasticsearch: reads, by the percent-decoded path. A reserved word counts
    /// as a statement only in statement position.
    /// </summary>
    internal static string? ReadOnlyError(DataExplorerLanguage language, string query, DataExplorerDialect? dialect = null)
    {
        var tooLong = Limits.QueryLengthError(query);
        if (tooLong is not null) return tooLong;
        switch (language)
        {
            case DataExplorerLanguage.Sql:
                return SqlReadOnly.ReadOnlyError(query, dialect);
            case DataExplorerLanguage.Shell:
            case DataExplorerLanguage.Json:
                // MongoDB sources use either language
                return MongoPolicy.ReadOnlyError(query);
            case DataExplorerLanguage.Redis:
                return RedisPolicy.ReadOnlyError(query);
            case DataExplorerLanguage.Elasticsearch:
                return ElasticsearchPolicy.ReadOnlyError(query);
            default:
                return $"Read-only source: {LanguageName(language)} queries cannot be checked; set readOnly: false to allow them";
        }
    }

    /// <summary>Why a query's text cannot be read at all (Mongo, the language the policy parses itself), or null.</summary>
    internal static string? QueryParseError(DataExplorerLanguage language, string query)
    {
        if (language is not (DataExplorerLanguage.Shell or DataExplorerLanguage.Json)) return null;
        var parsed = MongoQueryParser.Parse(query);
        return parsed.IsError
            ? $"{parsed.Error}. Arguments are data, not code: use JSON, ObjectId(\"...\"), ISODate(\"...\"), NumberLong(...) or NumberDecimal(\"...\")"
            : null;
    }

    /// <summary>The objects a query names, by language, or why they cannot be told; null when they cannot be told.</summary>
    internal static ObjectsOrError? QueryObjectsOrError(DataExplorerLanguage language, string query, List<SqlToken>[]? tokenSets = null, DataExplorerDialect? dialect = null)
    {
        switch (language)
        {
            case DataExplorerLanguage.Sql:
                {
                    // A lone carriage return: the objects cannot be told (see SqlReadOnly.ReadOnlyError)
                    if (HasLoneCarriageReturn(query)) return null;
                    var objects = SqlObjects.OrUndefined(query, tokenSets, dialect);
                    return objects is null ? null : new ObjectsOrError(objects, null);
                }
            case DataExplorerLanguage.Shell:
            case DataExplorerLanguage.Json:
                {
                    var found = MongoPolicy.ObjectsOrError(query);
                    return found is null ? null : new ObjectsOrError(found.Collections, found.Error);
                }
            case DataExplorerLanguage.Redis:
                {
                    var keys = RedisPolicy.Objects(query);
                    return keys is null ? null : new ObjectsOrError(keys, null);
                }
            case DataExplorerLanguage.Elasticsearch:
                {
                    var indices = ElasticsearchPolicy.Objects(query);
                    return indices is null ? null : new ObjectsOrError(indices, null);
                }
            default:
                return null;
        }
    }

    /// <summary>The objects a query names, by language; null when they cannot be told (then refused under <c>AllowedObjects</c>).</summary>
    internal static List<string>? QueryObjects(DataExplorerLanguage language, string query)
    {
        if (Limits.QueryTooLong(query)) return null;
        var objects = QueryObjectsOrError(language, query);
        return objects?.Objects;
    }

    /// <summary>
    /// Why the query is refused under <c>AllowedObjects</c>, or null: it runs query text, or names an object no pattern allows.
    /// SQL objects are the tables it reads and the targets it writes, locks, grants on, drops, renames or comments on; a statement
    /// whose target cannot be told is refused. Elasticsearch: every part of the decoded index list.
    /// </summary>
    internal static string? ObjectsError(DataExplorerProviderOptions options, string query, IReadOnlySet<string>? parameterNames = null)
    {
        var patterns = options.AllowedObjects;
        if (patterns == null || patterns.Count == 0) return null;
        var tooLong = Limits.QueryLengthError(query);
        if (tooLong is not null) return tooLong;
        // A lone carriage return: the objects cannot be told (see SqlReadOnly.ReadOnlyError)
        if (options.Language == DataExplorerLanguage.Sql && HasLoneCarriageReturn(query)) return "This source only accepts queries that name the objects they read";
        var tokenSets = options.Language == DataExplorerLanguage.Sql ? TokenSetsOf(query) : null;
        var restricted = RestrictedQueryError(options.Language, query, tokenSets, options.Dialect);
        if (restricted is not null) return restricted;
        if (tokenSets is not null)
        {
            // A text the grammar models: every object it names must be allowed, and the whole text must parse (see SqlRestricted)
            var unreadable = SqlRestricted.IdentifierNameError(options, query, parameterNames);
            if (unreadable is not null) return unreadable;
            var checkedObjects = SqlRestricted.ObjectsCheck(options, query, parameterNames);
            if (!checkedObjects.Unmodelled) return checkedObjects.Error;
            var unmodelled = SqlRestricted.UnmodelledStatementError(query, options.Dialect, tokenSets);
            if (unmodelled is not null) return unmodelled;
        }
        var unfollowable = tokenSets is not null ? SqlObjects.Unfollowable(tokenSets) : null;
        if (unfollowable is not null) return unfollowable;
        var objects = QueryObjectsOrError(options.Language, query, tokenSets, options.Dialect);
        if (objects is null) return "This source only accepts queries that name the objects they read";
        if (objects.Objects is null) return objects.Error;
        var denied = objects.Objects.FirstOrDefault(o => !Patterns.IsObjectAllowed(o, patterns, options.Language));
        // An empty name (`DESCRIBE [`) is no object: Node's `denied ? ... : undefined` lets it through, and so does this
        return denied is { Length: > 0 } ? $"'{denied}' is not available on this source" : null;
    }

    /// <summary>
    /// Why a query is refused on a source that restricts what it shows (<c>AllowedObjects</c>, <c>MaskColumns</c> or
    /// <c>DropColumns</c>) whatever objects it names: SQL that runs query text or names a table as a string, and Mongo server-side JavaScript.
    /// </summary>
    internal static string? RestrictedQueryError(DataExplorerLanguage language, string query, List<SqlToken>[]? tokenSets = null, DataExplorerDialect? dialect = null) => language switch
    {
        DataExplorerLanguage.Sql => SqlReadOnly.QueryTextIn(tokenSets ?? TokenSetsOf(query), query, dialect),
        DataExplorerLanguage.Shell or DataExplorerLanguage.Json => MongoPolicy.RestrictedError(query),
        _ => null,
    };

    /// <summary>
    /// Whether one statement cannot be undone, or cannot be told to (only meaningful for a statement that writes): SQL <c>DROP</c>, <c>TRUNCATE</c>,
    /// <c>ALTER ... DROP</c>, <c>DELETE</c> and <c>UPDATE</c> with no condition (see <see cref="SqlStatements.SqlIrreversible"/>); Mongo <c>deleteMany</c> /
    /// <c>updateMany</c> (and any <c>delete*</c> / <c>update*</c> but the <c>One</c> forms) with an empty or missing filter, and a text the Mongo reader
    /// refuses. Other languages: false.
    /// </summary>
    internal static bool StatementIrreversible(DataExplorerLanguage language, string statement, DataExplorerDialect? dialect = null)
    {
        if (Limits.QueryTooLong(statement)) return true;
        switch (language)
        {
            case DataExplorerLanguage.Sql:
                return SqlStatements.SqlIrreversible(statement, dialect);
            case DataExplorerLanguage.Shell:
            case DataExplorerLanguage.Json:
                {
                    var parsed = MongoQueryParser.Parse(statement);
                    if (parsed.IsError) return true;
                    if (parsed.Query is not MongoCallQuery call) return false;
                    var operation = call.Operation;
                    if (!(operation.StartsWith("delete", StringComparison.Ordinal) || operation.StartsWith("update", StringComparison.Ordinal))
                        || operation is "deleteOne" or "updateOne") return false;
                    return !(call.Args.Count > 0 && call.Args[0] is JsonObject filter && filter.Count > 0);
                }
            default:
                return false;
        }
    }

    /// <summary>
    /// What one statement does, by language. SQL: the first keyword after comments and a <c>WITH</c> prefix; a statement that reads
    /// but holds a write word, or calls a function that acts outside the transaction, is other-write. A piece that holds several
    /// statements, a routine or a T-SQL block is the most severe kind of anything in it. Mongo: by operation; a text the reader
    /// refuses is other-write. Redis and Elasticsearch: read when the read-only check accepts it, else other-write.
    /// </summary>
    internal static DataExplorerStatementKind StatementKind(DataExplorerLanguage language, string statement, DataExplorerDialect? dialect = null)
    {
        if (Limits.QueryTooLong(statement)) return DataExplorerStatementKind.OtherWrite;
        switch (language)
        {
            case DataExplorerLanguage.Sql:
                return SqlStatements.StatementKind(statement, dialect);
            case DataExplorerLanguage.Shell:
            case DataExplorerLanguage.Json:
                {
                    var parsed = MongoQueryParser.Parse(statement);
                    if (parsed.IsError) return DataExplorerStatementKind.OtherWrite;
                    if (parsed.Query is not MongoCallQuery call) return DataExplorerStatementKind.Read;
                    // $out and $merge write a collection, whatever the operation reads
                    if (MongoPolicy.HasWriteStage(call.Args)) return DataExplorerStatementKind.OtherWrite;
                    if (MongoQueryParser.ReadOperations.Contains(call.Operation)) return DataExplorerStatementKind.Read;
                    if (call.Operation.StartsWith("insert", StringComparison.Ordinal)) return DataExplorerStatementKind.Insert;
                    if (call.Operation.StartsWith("update", StringComparison.Ordinal)) return DataExplorerStatementKind.Update;
                    if (call.Operation.StartsWith("delete", StringComparison.Ordinal)) return DataExplorerStatementKind.Delete;
                    return DataExplorerStatementKind.OtherWrite;
                }
            case DataExplorerLanguage.Redis:
            case DataExplorerLanguage.Elasticsearch:
                return ReadOnlyError(language, statement) is null ? DataExplorerStatementKind.Read : DataExplorerStatementKind.OtherWrite;
            default:
                return DataExplorerStatementKind.OtherWrite;
        }
    }

    /// <summary>
    /// The count that tells what a write touches, or null when it cannot be told safely. SQL: exactly <c>UPDATE &lt;one table&gt; SET ...
    /// [WHERE ...]</c> or <c>DELETE FROM &lt;one table&gt; [WHERE ...]</c> (no join, table list, <c>USING</c>, subquery target,
    /// <c>RETURNING</c>/<c>OUTPUT</c>, <c>LIMIT</c>/<c>TOP</c> or CTE). Mongo <c>updateOne</c>, <c>updateMany</c>, <c>deleteOne</c>, <c>deleteMany</c>:
    /// <c>countDocuments</c> of the filter.
    /// </summary>
    internal static DataExplorerWriteEstimate? WriteEstimateQuery(DataExplorerLanguage language, string statement, DataExplorerDialect? dialect = null)
    {
        if (Limits.QueryTooLong(statement)) return null;
        return language switch
        {
            DataExplorerLanguage.Sql => SqlStatements.WriteEstimate(statement, dialect),
            DataExplorerLanguage.Shell or DataExplorerLanguage.Json => MongoPolicy.WriteEstimate(statement),
            _ => null,
        };
    }
}
