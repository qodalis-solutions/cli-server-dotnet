using System.Runtime.CompilerServices;
using Qodalis.Server.Abstractions.DataExplorer;

namespace Qodalis.Server.Services.DataExplorerPolicyParts;

/*
 * Patterns come from a source's configuration (AllowedObjects, MaskColumns, DropColumns); the text a request
 * brings (a table, a key, an index, a field, a column) is only ever the SUBJECT of a match against them. No regular
 * expression is built from request text anywhere in the policy, and the matcher here never backtracks more than
 * once per `*`, so a name of a hundred thousand characters costs a hundred thousand steps, not an hour.
 */

/// <summary>A set of glob patterns compiled once: exact names in a set, wildcard patterns for the linear matcher.</summary>
internal sealed class PatternSet
{
    private readonly HashSet<string> _exact = new(StringComparer.Ordinal);
    private readonly List<string> _wild = [];

    /// <summary>The last dotted part of each dotted pattern (<c>users.ssn</c> becomes <c>ssn</c>), for results that carry no table.</summary>
    private readonly HashSet<string> _partExact = new(StringComparer.Ordinal);

    private readonly List<string> _partWild = [];
    private readonly bool _caseInsensitive;
    private readonly bool _deny;

    internal int Size { get; }

    /// <param name="patterns">The glob patterns.</param>
    /// <param name="caseInsensitive">Names compare case-insensitively (SQL names and column patterns), else exactly (Redis keys, Mongo collections).</param>
    /// <param name="deny">
    /// The set is a deny rule (masked or dropped columns): names compare by <see cref="JsText.FoldName"/> (NFKD, marks removed, <c>toLowerCase</c>, <c>ı</c> as <c>i</c>;
    /// on the query side and on the result side alike), so a look-alike spelling hits the rule too. An allow rule (<c>allowedObjects</c>) never folds that far: a look-alike
    /// must NOT match what is allowed.
    /// </param>
    internal PatternSet(IEnumerable<string>? patterns, bool caseInsensitive, bool deny = false)
    {
        _caseInsensitive = caseInsensitive;
        _deny = deny;
        var size = 0;
        foreach (var raw in patterns ?? [])
        {
            if (string.IsNullOrEmpty(raw)) continue;
            var unquoted = StripRuleQuotes(raw);
            if (unquoted.Length == 0) continue;
            size++;
            var pattern = Key(unquoted);
            if (pattern.Contains('*')) _wild.Add(pattern);
            else _exact.Add(pattern);
            var dot = pattern.LastIndexOf('.');
            if (dot >= 0 && dot < pattern.Length - 1)
            {
                var part = pattern[(dot + 1)..];
                // A dotted pattern that ends in nothing but wildcards (`users.*`) names no column: a SQL result carries no table
                if (part.All(c => c == '*')) continue;
                if (part.Contains('*')) _partWild.Add(part);
                else _partExact.Add(part);
            }
        }
        Size = size;
    }

    /// <summary>
    /// A rule written with the quotes of SQL (<c>"salary"</c>, <c>[salary]</c>, <c>`salary`</c>, <c>'salary'</c>, <c>emp."salary"</c>, <c>"emp"."salary"</c>) is the
    /// same rule unquoted: one layer of matching quotes or brackets is removed from each dot-separated part.
    /// </summary>
    internal static string StripRuleQuotes(string pattern)
    {
        if (pattern.AsSpan().IndexOfAny("\"'`[]") < 0) return pattern;
        var parts = pattern.Split('.');
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            if (part.Length < 2) continue;
            var first = part[0];
            var last = part[^1];
            if ((first == '"' && last == '"') || (first == '\'' && last == '\'') || (first == '`' && last == '`') || (first == '[' && last == ']')) parts[i] = part[1..^1];
        }
        return string.Join('.', parts);
    }

    private string Key(string name) => !_caseInsensitive ? name : _deny ? JsText.FoldName(name) : JsText.ToLower(name);

    /// <summary>Whether <paramref name="name"/> matches a pattern as a whole.</summary>
    internal bool Matches(string name)
    {
        if (Size == 0) return false;
        var key = Key(name);
        if (_exact.Contains(key)) return true;
        foreach (var pattern in _wild) if (Patterns.WildcardMatch(pattern, key)) return true;
        return false;
    }

    /// <summary>
    /// Whether a bare column name matches a pattern or the last part of a dotted one (<c>users.ssn</c>, <c>*.ssn</c> match a
    /// column called <c>ssn</c>: a SQL result says which column it is, not which table it came from). A dotted pattern
    /// whose last part is only a wildcard (<c>users.*</c>) matches nothing here.
    /// </summary>
    internal bool MatchesColumnName(string name)
    {
        if (Size == 0) return false;
        if (Matches(name)) return true;
        var key = Key(name);
        if (_partExact.Contains(key)) return true;
        foreach (var part in _partWild) if (Patterns.WildcardMatch(part, key)) return true;
        return false;
    }
}

/// <summary>The mask and drop patterns of a source, compiled once per options object.</summary>
internal sealed record ColumnPatterns(PatternSet Mask, PatternSet Drop, PatternSet All);

/// <summary>The linear wildcard matcher, the compiled patterns and the field path rules.</summary>
internal static class Patterns
{
    /// <summary>
    /// Whether <paramref name="text"/> matches the glob <paramref name="pattern"/> (<c>*</c> matches any run of
    /// characters, every other character, <c>?</c> too, matches itself; case-sensitive: lower-case both for a
    /// case-insensitive match). The two-pointer algorithm with one backtrack point: O(text x pattern) at worst, no
    /// exponential blow-up.
    /// </summary>
    internal static bool WildcardMatch(string pattern, string text)
    {
        var p = 0;
        var t = 0;
        var star = -1;
        var mark = 0;
        var pl = pattern.Length;
        var tl = text.Length;
        while (t < tl)
        {
            var pc = p < pl ? pattern[p] : -1;
            if (pc == '*')
            {
                star = p++;
                mark = t;
            }
            else if (pc == text[t])
            {
                p++;
                t++;
            }
            else if (star >= 0)
            {
                p = star + 1;
                t = ++mark;
            }
            else
            {
                return false;
            }
        }
        while (p < pl && pattern[p] == '*') p++;
        return p == pl;
    }

    private static readonly PatternSet NoPatterns = new(null, true);

    private sealed class Compiled(int length)
    {
        public readonly int Length = length;
        public PatternSet? Ci;
        public PatternSet? Cs;
        public PatternSet[]? ObjectCi;
        public PatternSet[]? ObjectCs;
    }

    private static readonly ConditionalWeakTable<IReadOnlyCollection<string>, Compiled> Cache = new();

    private static Compiled EntryFor(IReadOnlyCollection<string> patterns)
    {
        lock (Cache)
        {
            // An array changed after it was compiled (a pattern pushed) is compiled again
            if (Cache.TryGetValue(patterns, out var entry) && entry.Length == patterns.Count) return entry;
            Cache.Remove(patterns);
            entry = new Compiled(patterns.Count);
            Cache.Add(patterns, entry);
            return entry;
        }
    }

    /// <summary>The patterns of a deny rule (masked or dropped columns) compiled (once per list, cached): case-insensitive, names compared by <see cref="JsText.FoldName"/>.</summary>
    internal static PatternSet CompilePatterns(IReadOnlyCollection<string>? patterns, bool caseInsensitive = true)
    {
        if (patterns == null || patterns.Count == 0) return NoPatterns;
        var entry = EntryFor(patterns);
        lock (entry)
        {
            return caseInsensitive
                ? entry.Ci ??= new PatternSet(patterns, true, true)
                : entry.Cs ??= new PatternSet(patterns, false);
        }
    }

    private sealed class ColumnCache(IReadOnlyCollection<string>? mask, IReadOnlyCollection<string>? drop, int maskLength, int dropLength, DataExplorerMaskingMode mode, ColumnPatterns value)
    {
        public readonly IReadOnlyCollection<string>? Mask = mask;
        public readonly IReadOnlyCollection<string>? Drop = drop;
        public readonly int MaskLength = maskLength;
        public readonly int DropLength = dropLength;
        public readonly DataExplorerMaskingMode Mode = mode;
        public readonly ColumnPatterns Value = value;
    }

    private static readonly IReadOnlyCollection<string> NoRules = [];

    /// <summary>The masking mode a source runs in (<see cref="DataExplorerProviderOptions.Masking"/>; <c>Strict</c> unless set; an undefined value counts as <c>Strict</c> here, the registry refuses it when the source is registered).</summary>
    internal static DataExplorerMaskingMode MaskingModeOf(DataExplorerProviderOptions options) =>
        options.Masking is DataExplorerMaskingMode.Off or DataExplorerMaskingMode.Results ? options.Masking : DataExplorerMaskingMode.Strict;

    /// <summary>Whether the query-text checks of masks and drops run: only in <c>Strict</c> masking.</summary>
    internal static bool MaskTextChecksOn(DataExplorerProviderOptions options) => MaskingModeOf(options) == DataExplorerMaskingMode.Strict;

    /// <summary>The mask and drop rules that APPLY to a result: none when the mode is <c>Off</c>. Every place that reads the rules (results, browse, describe, relations, export) reads them here.</summary>
    internal static (IReadOnlyCollection<string> MaskColumns, IReadOnlyCollection<string> DropColumns) RuleColumns(DataExplorerProviderOptions options) =>
        MaskingModeOf(options) == DataExplorerMaskingMode.Off ? (NoRules, NoRules) : (options.MaskColumns, options.DropColumns);

    private static readonly ConditionalWeakTable<DataExplorerProviderOptions, ColumnCache> ColumnCaches = new();

    /// <summary>The mask and drop patterns of a source, compiled once per options object (compiled again when a list changed).</summary>
    internal static ColumnPatterns ColumnPatternsOf(DataExplorerProviderOptions options)
    {
        var (mask, drop) = RuleColumns(options);
        var mode = MaskingModeOf(options);
        var maskLength = mask?.Count ?? 0;
        var dropLength = drop?.Count ?? 0;
        lock (ColumnCaches)
        {
            if (ColumnCaches.TryGetValue(options, out var cached) && ReferenceEquals(cached.Mask, mask) && ReferenceEquals(cached.Drop, drop)
                && cached.MaskLength == maskLength && cached.DropLength == dropLength && cached.Mode == mode)
            {
                return cached.Value;
            }
            var value = new ColumnPatterns(
                CompilePatterns(mask),
                CompilePatterns(drop),
                new PatternSet(mask.Concat(drop), true, true));
            ColumnCaches.Remove(options);
            ColumnCaches.Add(options, new ColumnCache(mask, drop, maskLength, dropLength, mode, value));
            return value;
        }
    }

    /// <summary>Whether <paramref name="name"/> matches one of the glob <paramref name="patterns"/> (case-insensitive).</summary>
    internal static bool MatchesAny(string name, IReadOnlyCollection<string>? patterns) =>
        CompilePatterns(patterns).Matches(name);

    /// <summary>The object patterns compiled: all of them, and the ones without a dot (they also match the last part of a qualified name).</summary>
    private static PatternSet[] CompileObjectPatterns(IReadOnlyCollection<string> patterns, bool caseInsensitive)
    {
        var entry = EntryFor(patterns);
        lock (entry)
        {
            if (caseInsensitive)
            {
                return entry.ObjectCi ??= [new PatternSet(patterns, true), new PatternSet(patterns.Where(p => !p.Contains('.')), true)];
            }
            return entry.ObjectCs ??= [new PatternSet(patterns, false), new PatternSet(patterns.Where(p => !p.Contains('.')), false)];
        }
    }

    /// <summary>
    /// Whether an object name is allowed. SQL: a pattern with a dot matches the qualified name, one without matches
    /// the last part (a table in any schema). Every other language (and any <paramref name="language"/> given that is
    /// not SQL): the pattern matches the whole name, since a dot is no schema there (<c>secret.orders</c> is another
    /// Mongo collection than <c>orders</c>, <c>.security-7</c> another index than <c>security*</c>). Redis key patterns
    /// and Elasticsearch index patterns in the query are matched as written (<c>rates:*</c> is allowed by
    /// <c>rates:*</c>, <c>*</c> is not). Without a language the SQL rule applies. This is the one rule: the queries and
    /// the schema listing both use it. SQL names match case-insensitively, every other language case-sensitively. A
    /// bare SQL Server pattern also covers the same table on a linked server (<c>srv.db.dbo.orders</c> is decided by
    /// its last part); a pattern with a dot does not.
    /// </summary>
    internal static bool IsObjectAllowed(string name, IReadOnlyCollection<string> patterns, DataExplorerLanguage? language = null)
    {
        var wholeName = language is not null && language != DataExplorerLanguage.Sql;
        // SQL names are case-insensitive; Redis keys, Mongo collections and Elasticsearch indices are not
        if (wholeName) return CompileObjectPatterns(patterns, false)[0].Matches(name);
        // SQL: as the query check reads a name (follow-up 7): a pattern with a dot matches a name of as many parts, part by part, `*` inside a part only;
        // a pattern without one matches the last part of a name of any length
        var names = name.Split('.').Select(JsText.AsciiLower).ToArray();
        foreach (var pp in SqlPatternParts(patterns))
        {
            if (pp.Length == 1)
            {
                if (WildcardMatch(JsText.AsciiLower(pp[0]), names[^1])) return true;
            }
            else if (pp.Length == names.Length && pp.Select((part, i) => WildcardMatch(JsText.AsciiLower(part), names[i])).All(x => x)) return true;
        }
        return false;
    }

    // ── SQL object names (the recogniser's) ─────────────────────────

    /// <summary>One part of an object name as the text wrote it.</summary>
    internal sealed record SqlNamePart(string Text, bool Quoted);

    private static List<string[]> SqlPatternParts(IReadOnlyCollection<string> patterns)
    {
        var list = new List<string[]>();
        foreach (var raw in patterns)
        {
            if (string.IsNullOrEmpty(raw)) continue;
            var unquoted = PatternSet.StripRuleQuotes(raw);
            if (unquoted.Length > 0) list.Add(unquoted.Split('.'));
        }
        return list;
    }

    /// <summary>
    /// The name an engine resolves a written name part to, for comparison with an <c>allowedObjects</c> pattern part (live, 2026-12-27): PostgreSQL folds an
    /// unquoted name to lower case and compares a quoted one exactly; MySQL compares exactly (table and database names are case-sensitive on Linux, the
    /// default; a name is never folded); SQL Server and SQLite compare without regard to ASCII case, and SQL Server also ignores the spaces at the end of a name.
    /// </summary>
    private static string ResolvedSqlName(SqlNamePart part, SqlGrammarDialect dialect) => dialect switch
    {
        SqlGrammarDialect.Postgres => part.Quoted ? part.Text : JsText.AsciiLower(part.Text),
        SqlGrammarDialect.Mysql => part.Text,
        SqlGrammarDialect.Mssql => JsText.AsciiLower(part.Text.TrimEnd(' ')),
        _ => JsText.AsciiLower(part.Text),
    };

    private static readonly HashSet<string> SqlCatalogSchemas = new(["sys", "information_schema", "pg_catalog", "pg_toast", "mysql", "performance_schema"], StringComparer.Ordinal);

    /// <summary>SQL Server's compatibility views, reachable without a schema (<c>SELECT * FROM sysobjects</c>).</summary>
    private static readonly HashSet<string> MssqlCompatibilityViews = new(
    [
        "sysobjects", "syscolumns", "sysindexes", "sysindexkeys", "sysusers", "sysdatabases", "syslogins", "sysprocesses", "sysforeignkeys", "sysconstraints",
        "syscomments", "sysdepends", "sysfiles", "sysfilegroups", "sysmembers", "sysmessages", "sysperfinfo", "syspermissions", "sysprotects", "sysreferences",
        "systypes", "sysxlogins", "sysservers", "syscharsets", "syscurconfigs", "sysconfigures", "syslanguages", "syslockinfo", "sysremotelogins", "sysoledbusers",
    ], StringComparer.Ordinal);

    /// <summary>
    /// Whether resolved name parts name a system catalog or information schema: a part before the last is a catalog schema (<c>sys.columns</c>, <c>db.sys.objects</c>,
    /// <c>information_schema.columns</c>, <c>pg_catalog.pg_class</c>, <c>mysql.user</c>, <c>performance_schema.x</c>), or the last part alone is one the engine resolves without a
    /// schema (<c>pg_*</c> on PostgreSQL, <c>sqlite_*</c> on SQLite, SQL Server's <c>sysobjects</c> views).
    /// </summary>
    internal static bool IsSqlCatalogName(IReadOnlyList<string> names, SqlGrammarDialect dialect)
    {
        for (var i = 0; i < names.Count - 1; i++) if (SqlCatalogSchemas.Contains(JsText.AsciiLower(names[i]))) return true;
        var last = JsText.AsciiLower(names.Count > 0 ? names[^1] : string.Empty);
        return dialect switch
        {
            SqlGrammarDialect.Postgres => last.StartsWith("pg_", StringComparison.Ordinal),
            SqlGrammarDialect.Sqlite => last.StartsWith("sqlite_", StringComparison.Ordinal),
            SqlGrammarDialect.Mssql => MssqlCompatibilityViews.Contains(last),
            _ => false,
        };
    }

    /// <summary>
    /// Whether an object named by the parts a SQL text wrote is allowed by <c>allowedObjects</c>. A pattern with a dot matches a name of as many parts, each part
    /// against the pattern's part (<c>*</c> stands for any run of characters INSIDE a part, never across a dot: <c>sales.*</c> does not allow <c>sales.dbo.secret</c>); a pattern
    /// without a dot matches the last part of a name of any length (a table in any schema). Each part is compared as the dialect's engine resolves names
    /// (<see cref="ResolvedSqlName"/>): a quoted <c>"Users"</c> is not the pattern <c>users</c> on PostgreSQL, and <c>FROM Users</c> is not on MySQL.
    /// </summary>
    internal static bool IsSqlNameAllowed(IReadOnlyList<SqlNamePart> parts, IReadOnlyCollection<string> patterns, SqlGrammarDialect dialect)
    {
        if (parts.Count == 0) return false;
        var names = parts.Select(p => ResolvedSqlName(p, dialect)).ToArray();
        // A system catalog or information schema is never allowed by a wildcard pattern (`c*`, `sys.*`, `*`): it needs an exact entry (`sys.columns`)
        var catalog = IsSqlCatalogName(names, dialect);
        string Fold(string text) => dialect is SqlGrammarDialect.Postgres or SqlGrammarDialect.Mysql ? text : dialect == SqlGrammarDialect.Mssql ? JsText.AsciiLower(text.TrimEnd(' ')) : JsText.AsciiLower(text);
        foreach (var pp in SqlPatternParts(patterns))
        {
            if (catalog && pp.Any(x => x.Contains('*'))) continue;
            if (pp.Length == 1)
            {
                if (WildcardMatch(Fold(pp[0]), names[^1])) return true;
            }
            else if (pp.Length == names.Length)
            {
                var all = true;
                for (var i = 0; i < pp.Length && all; i++) all = WildcardMatch(Fold(pp[i]), names[i]);
                if (all) return true;
            }
        }
        return false;
    }

    // ── Field paths (Mongo and Elasticsearch) ───────────────────────

    /// <summary>A field path of more dotted parts than this is refused on a source with masks or drops (real fields nest a few levels).</summary>
    internal const int MaxFieldPathParts = 32;

    /// <summary>... and one longer than this.</summary>
    internal const int MaxFieldPathLength = 1024;

    /// <summary>Whether a field path is longer than the policy reads. Counts dots in one pass, no split.</summary>
    internal static bool FieldPathTooLong(string path)
    {
        if (path.Length > MaxFieldPathLength) return true;
        var parts = 1;
        foreach (var c in path) if (c == '.' && ++parts > MaxFieldPathParts) return true;
        return false;
    }

    /// <summary>
    /// The name of a mask or drop pattern a field path hits, by the whole path, a dotted prefix of it or one of its parts
    /// (<c>contact.email</c> is hit by <c>email</c>, <c>contact.email</c>, <c>*.email</c> and <c>contact.*</c>); null for none.
    /// One pass over the path, each prefix matched once; a path over the caps (<see cref="FieldPathTooLong"/>) is not read
    /// (callers refuse it first, see <see cref="FieldPathError"/>).
    /// </summary>
    internal static string? FieldMaskHit(string path, PatternSet patterns)
    {
        if (patterns.Size == 0 || FieldPathTooLong(path)) return null;
        var start = 0;
        for (; ; )
        {
            var dot = path.IndexOf('.', start);
            var end = dot < 0 ? path.Length : dot;
            var prefix = path[..end];
            if (patterns.Matches(prefix)) return prefix;
            var part = path[start..end];
            if (patterns.Matches(part)) return part;
            if (dot < 0) return null;
            start = dot + 1;
        }
    }

    /// <summary>
    /// Why a field path named by a request is refused on a source with masks or drops: it is longer than the policy reads,
    /// or it is (or goes through) a masked field. Null when it is no masked field.
    /// </summary>
    internal static string? FieldPathError(string path, PatternSet patterns)
    {
        if (patterns.Size == 0) return null;
        if (FieldPathTooLong(path)) return $"This source masks columns: a field path of more than {MaxFieldPathParts} parts is not allowed";
        var hit = FieldMaskHit(path, patterns);
        return hit is not null ? Limits.MaskedColumnMessage(hit) : null;
    }

    /// <summary>Whether a field name written in a request holds a wildcard (<c>*</c>, <c>?</c>): the request must name fields exactly on a masked source.</summary>
    internal static bool HasWildcard(string field) => field.Contains('*') || field.Contains('?');
}
