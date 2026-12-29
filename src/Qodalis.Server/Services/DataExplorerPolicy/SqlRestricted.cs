using Qodalis.Server.Abstractions.DataExplorer;
using static Qodalis.Server.Services.DataExplorerPolicyParts.SqlLexer;

namespace Qodalis.Server.Services.DataExplorerPolicyParts;

/*
 * The checks of a restricted SQL source (`AllowedObjects`, or masks and drops in `strict` masking) that read a text with the grammar of
 * `SqlGrammar`: the text is accepted only when every reading of the source's dialect parses ALL of it; the facts the parse keeps are then judged
 * against the source's rules here. A statement the grammar does not model at all (anything but a query, INSERT, UPDATE or DELETE) is `Unmodelled`:
 * the callers fall back to the walkers of `SqlObjects` and `SqlMasks` for it, and refuse a query inside it. Port of Node's `sql-restricted.ts`.
 */

/// <summary>A reading of the text and what the grammar made of it.</summary>
internal sealed record ReadingResult(SqlGrammarDialect Dialect, GrammarResult Result);

/// <summary>The text parsed under every reading of the source's dialect.</summary>
internal sealed class RestrictedParse
{
    /// <summary>Every reading of the source's dialect, with what it made of the text.</summary>
    internal required List<ReadingResult> Readings { get; init; }

    /// <summary>A refusal of the grammar (in the first reading that refuses), or null when every reading parsed all of the text.</summary>
    internal string? Error { get; init; }

    /// <summary>The text starts with a statement the grammar does not model (every reading agrees).</summary>
    internal bool Unmodelled { get; init; }

    /// <summary>The names (words and quoted names) the text writes with a character outside printable ASCII, as written, with where each starts.</summary>
    internal List<(string Name, int At)> NonAscii { get; init; } = [];

    /// <summary>The names longer than the engine's limit under some reading (PostgreSQL 63 bytes, MySQL 64 characters, SQL Server 128).</summary>
    internal List<(string Name, int At, string Limit)> Overlong { get; init; } = [];
}

/// <summary>The answer of <see cref="SqlRestricted.ObjectsCheck"/>: not modelled, or the refusal (null when every object is allowed).</summary>
internal sealed record RestrictedObjects(bool Unmodelled, string? Error, List<string> Objects);

/// <summary>The answer of <see cref="SqlRestricted.MaskCheck"/>.</summary>
internal sealed record MaskCheckResult(string? Error, bool Grammar, List<MaskedReference> References);

internal static class SqlRestricted
{
    internal static SqlGrammarDialect GrammarDialectOf(SqlReading reading)
    {
        if (reading.TsqlLiterals) return SqlGrammarDialect.Mssql;
        if (reading.EStrings || reading.DollarQuotes) return SqlGrammarDialect.Postgres;
        if (reading.MysqlComments) return SqlGrammarDialect.Mysql;
        return SqlGrammarDialect.Sqlite;
    }

    /// <summary>The longest identifier an engine keeps (PostgreSQL cuts at 63 bytes, MySQL and SQL Server refuse longer ones; SQLite has no limit).</summary>
    private static (Func<string, int> Size, int Max, string Label)? IdentifierLimit(SqlGrammarDialect dialect) => dialect switch
    {
        SqlGrammarDialect.Postgres => (n => System.Text.Encoding.UTF8.GetByteCount(n), 63, "63 bytes (PostgreSQL)"),
        SqlGrammarDialect.Mysql => (n => n.Length, 64, "64 characters (MySQL)"),
        SqlGrammarDialect.Mssql => (n => n.Length, 128, "128 characters (SQL Server)"),
        _ => null,
    };

    /// <summary>Whether the name holds a character outside printable ASCII (JavaScript's <c>/[^\x20-\x7e]/</c>).</summary>
    internal static bool HasNonPrintableAscii(string name)
    {
        foreach (var c in name) if (c < 0x20 || c > 0x7e) return true;
        return false;
    }

    private sealed record CachedParse(string Key, RestrictedParse Parse);

    private static volatile CachedParse? _lastParse;

    /// <summary>Parses the text under every reading of the dialect (the last text parsed is kept: the checks of one request read the same text).</summary>
    internal static RestrictedParse Parse(string query, DataExplorerDialect? dialect, IReadOnlySet<string>? parameterNames = null)
    {
        // The names a PostgreSQL `@name` binds to: the request's parameters (the statement declares none of its own there)
        IReadOnlySet<string>? bound = null;
        if (parameterNames is { Count: > 0 })
        {
            var own = new HashSet<string>(Qodalis.Server.Abstractions.DataExplorer.DataExplorerParameterBinder.DeclaredNames(query, Qodalis.Server.Abstractions.DataExplorer.SqlParameterStyle.Dollar).Select(JsText.AsciiLower), StringComparer.Ordinal);
            bound = new HashSet<string>(parameterNames.Where(n => !own.Contains(JsText.AsciiLower(n))), StringComparer.Ordinal);
        }
        var key = $"{(dialect is null ? string.Empty : DialectName(dialect.Value))}\0{(bound is null ? string.Empty : string.Join(",", bound.OrderBy(n => n, StringComparer.Ordinal)))}\0{query}";
        var last = _lastParse;
        if (last is not null && string.Equals(last.Key, key, StringComparison.Ordinal)) return last.Parse;
        var readings = new List<ReadingResult>();
        string? error = null;
        var unmodelledCount = 0;
        var nonAscii = new Dictionary<string, int>(StringComparer.Ordinal);
        var nonAsciiOrder = new List<string>();
        var overlong = new Dictionary<string, (int At, string Limit)>(StringComparer.Ordinal);
        var overlongOrder = new List<string>();
        var list = ReadingsFor(dialect);
        foreach (var reading in list)
        {
            SqlTokenList tokens;
            try
            {
                tokens = Tokenize(query, reading, true, true);
            }
            catch (Exception)
            {
                // The tokeniser failed on this text: refused, never accepted
                readings.Add(new ReadingResult(GrammarDialectOf(reading), new GrammarResult { Error = SqlGrammar.InternalRefusal }));
                error ??= SqlGrammar.InternalRefusal;
                continue;
            }
            var gd = GrammarDialectOf(reading);
            var limit = IdentifierLimit(gd);
            foreach (var tk in tokens)
            {
                if (tk.Kind != SqlTokenKind.Word && tk.Kind != SqlTokenKind.Ident) continue;
                if (HasNonPrintableAscii(tk.Raw) && !nonAscii.ContainsKey(tk.Raw))
                {
                    nonAscii[tk.Raw] = tk.Start;
                    nonAsciiOrder.Add(tk.Raw);
                }
                if (limit is not null && !tk.Dq && limit.Value.Size(tk.Raw) > limit.Value.Max && !overlong.ContainsKey(tk.Raw))
                {
                    overlong[tk.Raw] = (tk.Start, limit.Value.Label);
                    overlongOrder.Add(tk.Raw);
                }
            }
            GrammarResult result;
            if (tokens.Unclassified is not null)
            {
                result = new GrammarResult { Error = $"This source only accepts queries its checks fully understand: the text holds the character {DescribeUnclassified(tokens.Unclassified.Value)}, which databases read differently (remove it, or put it inside a string)" };
            }
            else if (tokens.Count == 0)
            {
                // Nothing to run
                result = new GrammarResult { Recognition = new Recognition() };
            }
            else
            {
                result = SqlGrammar.Recognise(tokens, gd, gd == SqlGrammarDialect.Mssql, bound);
            }
            if (!result.Ok && result.Unmodelled) unmodelledCount++;
            else if (!result.Ok) error ??= result.Error;
            readings.Add(new ReadingResult(gd, result));
        }
        var unmodelled = false;
        if (unmodelledCount == list.Length)
        {
            unmodelled = true;
        }
        else if (unmodelledCount > 0)
        {
            error ??= "This source only accepts queries its checks fully understand: the text starts with a different statement under another reading of the SQL dialect (write the statement plainly)";
        }
        var parse = new RestrictedParse
        {
            Readings = readings,
            Error = error,
            Unmodelled = unmodelled,
            NonAscii = nonAsciiOrder.Select(n => (n, nonAscii[n])).ToList(),
            Overlong = overlongOrder.Select(n => (n, overlong[n].At, overlong[n].Limit)).ToList(),
        };
        _lastParse = new CachedParse(key, parse);
        return parse;
    }

    private static string DialectName(DataExplorerDialect dialect) => dialect switch
    {
        DataExplorerDialect.Postgres => "postgres",
        DataExplorerDialect.Mssql => "mssql",
        DataExplorerDialect.Mysql => "mysql",
        _ => "sqlite",
    };

    private static string DisplayName(IEnumerable<Patterns.SqlNamePart> parts) => string.Join(".", parts.Select(p => p.Text));

    /// <summary>
    /// The allowed-objects check of a text the grammar models: no error when every object is allowed, else the refusal. <c>Unmodelled</c> when the grammar
    /// does not model the statement (the caller falls back).
    /// </summary>
    internal static RestrictedObjects ObjectsCheck(DataExplorerProviderOptions options, string query, IReadOnlySet<string>? parameterNames = null)
    {
        var parse = Parse(query, options.Dialect, parameterNames);
        if (parse.Unmodelled) return new RestrictedObjects(true, null, []);
        IReadOnlyCollection<string> patterns = options.AllowedObjects ?? [];
        var names = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var reading in parse.Readings)
        {
            if (!reading.Result.Ok) continue;
            foreach (var o in reading.Result.Recognition!.Objects)
            {
                var shown = DisplayName(o.Parts);
                if (seen.Add(shown)) names.Add(shown);
                if (!Patterns.IsSqlNameAllowed(o.Parts, patterns, reading.Dialect))
                {
                    var hint = reading.Dialect is SqlGrammarDialect.Postgres or SqlGrammarDialect.Mysql
                        ? $" (names match as the database reads them: {(reading.Dialect == SqlGrammarDialect.Postgres ? "an unquoted name is folded to lower case, a quoted one is exact" : "case matters")})"
                        : string.Empty;
                    return new RestrictedObjects(false, $"'{shown}' is not available on this source{hint}", names);
                }
            }
        }
        // Every reading that parsed the text names only allowed objects; one that did not is the refusal (a hidden object found by another reading has priority: it is the more useful message)
        if (parse.Error is not null) return new RestrictedObjects(false, parse.Error, names);
        return new RestrictedObjects(false, null, names);
    }

    private static string NonPlainMessage(Mention m)
    {
        if (m.Use == "alias") return $"Masked column '{m.Name}' can only be selected by its own name: it is used as the name of an alias, table alias or CTE (the mask follows the name; pick another alias)";
        var where = m.Use == "qualifier" ? "used as a name before a dot (a method or a field of it)"
            : m.Use == "field" ? "read as a field of an expression"
            : m.Clause == "the select list" ? "inside an expression or with an alias"
            : $"in {m.Clause}";
        return $"Masked column '{m.Name}' can only be selected by its own name: it is {where}. Select it as a plain item of the outermost SELECT list, without an alias, and filter, sort or join on other columns";
    }

    /// <summary>
    /// The mask and drop check of a text the grammar models: a masked or dropped column may appear only as a plain select item of the outermost select; <c>*</c>
    /// and <c>alias.*</c> only as a complete plain item of it; a bare table or alias name is no value; NATURAL joins, JSON operators and functions, and a positional
    /// ORDER BY / GROUP BY that points at a masked item, or follows a <c>*</c>, are refused. <c>null</c> when the grammar does not model the statement.
    /// </summary>
    internal static MaskCheckResult? MaskCheck(DataExplorerProviderOptions options, string query, IReadOnlySet<string>? knownColumns = null, IReadOnlySet<string>? parameterNames = null)
    {
        var parse = Parse(query, options.Dialect, parameterNames);
        if (parse.Unmodelled) return null;
        var patterns = Patterns.ColumnPatternsOf(options).All;
        var found = new Dictionary<string, MaskedReference>(StringComparer.Ordinal);
        var order = new List<string>();
        string? error = null;
        // The refusal that is told: the most telling kind (a whole row, a masked column, `*`, ...), then the first in the text
        var bestRank = int.MaxValue;
        var firstAt = int.MaxValue;
        void Refuse(string message, int at, int rank = 1)
        {
            if (rank < bestRank || (rank == bestRank && at < firstAt))
            {
                error = message;
                bestRank = rank;
                firstAt = at;
            }
        }
        foreach (var reading in parse.Readings)
        {
            if (!reading.Result.Ok) continue;
            var result = reading.Result.Recognition!;
            var dialect = reading.Dialect;
            foreach (var m in result.Mentions)
            {
                if (!patterns.MatchesColumnName(m.Name)) continue;
                var key = JsText.FoldName(m.Name);
                if (found.TryGetValue(key, out var seen)) found[key] = new MaskedReference(seen.Name, seen.Plain && m.Plain);
                else
                {
                    found[key] = new MaskedReference(m.Name, m.Plain);
                    order.Add(key);
                }
                if (!m.Plain) Refuse(NonPlainMessage(m), m.At, 2);
            }
            foreach (var m in result.Mentions)
            {
                if (dialect == SqlGrammarDialect.Postgres && m.Qual is not null && m.Scope is not null && m.Scope.Has(SqlGrammar.RowKey(m.Qual)) && !patterns.MatchesColumnName(m.Name))
                {
                    if (knownColumns is not null ? !knownColumns.Contains(JsText.FoldName(m.Name)) : SqlLists.SqlRowFunctionsPostgres.Contains(JsText.AsciiLower(m.Name)))
                    {
                        Refuse(Limits.WholeRowMessage($"{m.Qual}.{m.Name}"), m.At, 0);
                    }
                }
            }
            foreach (var q in result.Qualifiers)
            {
                if (patterns.MatchesColumnName(q.Name) && !q.Scope.Has(SqlGrammar.RowKey(q.Name)))
                {
                    var key = JsText.FoldName(q.Name);
                    if (found.TryGetValue(key, out var seen)) found[key] = new MaskedReference(seen.Name, false);
                    else
                    {
                        found[key] = new MaskedReference(q.Name, false);
                        order.Add(key);
                    }
                    Refuse(NonPlainMessage(new Mention { Name = q.Name, Plain = false, At = q.At, Clause = "a qualifier", Use = "qualifier" }), q.At, 2);
                }
            }
            foreach (var b in result.BareRefs)
            {
                if (b.Scope.Has(SqlGrammar.RowKey(b.Name))) Refuse(Limits.WholeRowMessage(b.Name), b.At, 0);
            }
            foreach (var s in result.Stars)
            {
                if (!s.Plain && !s.Exempt)
                {
                    Refuse(Limits.MaskedRefusal($"`{s.Text}` anywhere but as a complete plain item of the outermost select list (name the columns; `*` is read only there, inside COUNT(...) and directly in EXISTS (...))"), s.At, 0);
                }
            }
            foreach (var at in result.Naturals)
            {
                Refuse(Limits.MaskedRefusal("NATURAL JOIN (it joins on every column of the same name, masked ones too; join with ON and name the columns)"), at, 3);
            }
            foreach (var at in result.AliasLists)
            {
                Refuse(Limits.MaskedRefusal("a column alias list (`WITH x(a, b) AS`; it renames columns, so the mask by name cannot follow them; alias the columns in the query instead)"), at, 3);
            }
            foreach (var j in result.Json)
            {
                Refuse(Limits.MaskedRefusal($"the JSON operator or function {j.What} (a JSON value may hold masked keys, hidden only when the whole value is selected; select the column itself)"), j.At, 4);
            }
            foreach (var pos in result.Positionals)
            {
                var items = pos.Select?.Items;
                if (items is null) continue;
                if (pos.N is null)
                {
                    // A numeric expression (`+2`, `1 + 1`): the engine may read it as a position; it can point at any item
                    var hasStar = items.Any(i => i.Kind == SelectItemKind.Star);
                    var maskedItem = items.FirstOrDefault(i => i.Kind == SelectItemKind.Column && i.Mention is not null && patterns.MatchesColumnName(i.Mention.Name));
                    if (hasStar) Refuse(Limits.MaskedRefusal($"{pos.Kind} with a number expression (an engine may read it as a position) when the select list has a `*` (name the columns, or sort by a column)"), pos.At, 3);
                    else if (maskedItem is not null) Refuse(Limits.MaskedRefusal($"{pos.Kind} with a number expression (an engine may read it as a position, here the masked column '{maskedItem.Mention!.Name}'; write a column name)"), pos.At, 3);
                    continue;
                }
                var n = pos.N.Value;
                var upTo = (int)Math.Min(n, items.Count);
                var starAt = items.Take(upTo).ToList().FindIndex(i => i.Kind == SelectItemKind.Star);
                if (starAt >= 0)
                {
                    Refuse(Limits.MaskedRefusal($"{pos.Kind} {SqlGrammar.JsNumber(n)} after a `*` in the select list (the position is not known; name the column)"), pos.At, 3);
                }
                else
                {
                    var item = n - 1 >= 0 && n - 1 < items.Count ? items[(int)(n - 1)] : null;
                    if (item is { Kind: SelectItemKind.Column, Mention: not null } && patterns.MatchesColumnName(item.Mention.Name))
                    {
                        Refuse(Limits.MaskedRefusal($"{pos.Kind} {SqlGrammar.JsNumber(n)}, which is the masked column '{item.Mention.Name}' (sort or group by another column)"), pos.At, 3);
                    }
                }
            }
        }
        var references = order.Select(k => found[k]).ToList();
        // A text that some reading could not follow is refused too, after the rules of the readings that could
        if (parse.Error is not null && error is null) return new MaskCheckResult(parse.Error, true, references);
        return new MaskCheckResult(error, false, references);
    }

    /// <summary>
    /// Why a statement the grammar does not model is refused on a restricted source, or null when the old walkers may judge it: a read that is no
    /// SELECT (<c>EXPLAIN</c>, <c>SHOW</c>, <c>DESCRIBE</c>, <c>TABLE</c>) is refused (only queries the checks fully understand are accepted), and a statement that is no
    /// INSERT, UPDATE or DELETE (DDL, <c>GRANT</c>, <c>TRUNCATE</c>, <c>MERGE</c>, ...) keeps its separate checks but may not hold a query (<c>CREATE VIEW ... AS SELECT</c>,
    /// <c>CREATE TABLE ... AS</c>, <c>CREATE TABLE ... AS TABLE</c>, <c>MERGE ... USING (SELECT ...)</c>).
    /// </summary>
    internal static string? UnmodelledStatementError(string query, DataExplorerDialect? dialect, List<SqlToken>[] tokenSets)
    {
        var tokens = tokenSets.Length > 0 ? tokenSets[0] : null;
        var first = tokens is { Count: > 0 } ? tokens[0] : null;
        if (first is null) return null;
        var head = first.Kind == SqlTokenKind.Word ? first.Value : first.Raw;
        if (SqlStatements.StatementKind(query, dialect) == DataExplorerStatementKind.Read)
        {
            return $"This source only accepts queries its checks fully understand: they cannot follow a {head} statement at position {first.Start + 1} (expected SELECT, WITH, VALUES, INSERT, UPDATE or DELETE; use the explain operation for a plan and the object browser for schemas)";
        }
        // `GRANT SELECT ON t TO x`: the privilege is no query
        if (head == "GRANT" || head == "REVOKE" || head == "DENY") return null;
        foreach (var set in tokenSets)
        {
            for (var i = 0; i < set.Count; i++)
            {
                var t = set[i];
                if (t.Kind != SqlTokenKind.Word) continue;
                if (t.Value == "SELECT" || t.Value == "VALUES" || (t.Value == "TABLE" && i > 0 && set[i - 1].Kind == SqlTokenKind.Word && set[i - 1].Value == "AS"))
                {
                    return $"This source only accepts queries its checks fully understand: they cannot follow a query ({t.Raw}) inside a {head} statement at position {t.Start + 1} (a query is accepted as a statement of its own, or inside INSERT, UPDATE and DELETE)";
                }
            }
        }
        return null;
    }

    /// <summary>
    /// The names (of a column, table, alias, function: any position) the checks of a restricted source cannot compare, or null. A name with a character
    /// outside printable ASCII is refused, quoted or not, in every dialect: SQL Server's collations read small capitals, <c>ß</c>, <c>æ</c>, <c>œ</c>, <c>þ</c> and thousands of
    /// ignorable code points as plain letters, and other engines fold in their own ways, so a rule by spelling cannot tell what the engine will resolve. The
    /// exception is a name a rule itself spells with such characters (<c>MaskColumns</c>, <c>DropColumns</c>, <c>AllowedObjects</c>): exactly that name, code point for
    /// code point (no folding), is accepted. A name longer than the engine's limit (PostgreSQL cuts it at 63 bytes) is refused too.
    /// </summary>
    internal static string? IdentifierNameError(DataExplorerProviderOptions options, string query, IReadOnlySet<string>? parameterNames = null)
    {
        var parse = Parse(query, options.Dialect, parameterNames);
        if (parse.NonAscii.Count > 0)
        {
            var rules = RuleNamesWithNonAscii(options);
            var refused = parse.NonAscii.FirstOrDefault(n => !rules.Contains(n.Name));
            if (refused.Name is not null)
            {
                var shown = refused.Name.Length > 40 ? refused.Name[..40] + "..." : refused.Name;
                return $"Names with non-ASCII characters cannot be checked on a restricted source; this source restricts what may be read: '{shown}' at position {refused.At + 1} is refused (write the name with ASCII characters, or ask the administrator to list this exact name in the source's rules)";
            }
        }
        if (parse.Overlong.Count > 0)
        {
            var longName = parse.Overlong[0];
            var shown = longName.Name.Length > 40 ? longName.Name[..40] + "..." : longName.Name;
            return $"The name '{shown}' at position {longName.At + 1} is longer than the database keeps ({longName.Limit}): it is cut or refused there, so a rule on a column cannot be compared with it; names that long are not accepted on a restricted source";
        }
        return null;
    }

    /// <summary>The names the rules spell with characters outside printable ASCII, exactly as written (quotes removed, wildcard parts left out).</summary>
    private static HashSet<string> RuleNamesWithNonAscii(DataExplorerProviderOptions options)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var list in new IEnumerable<string>?[] { options.MaskColumns, options.DropColumns, options.AllowedObjects })
        {
            foreach (var raw in list ?? [])
            {
                if (string.IsNullOrEmpty(raw) || !HasNonPrintableAscii(raw)) continue;
                foreach (var part in PatternSet.StripRuleQuotes(raw).Split('.')) if (HasNonPrintableAscii(part) && !part.Contains('*')) result.Add(part);
            }
        }
        return result;
    }
}
