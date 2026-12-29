using Qodalis.Server.Abstractions.DataExplorer;
using static Qodalis.Server.Services.DataExplorerPolicyParts.SqlLexer;

namespace Qodalis.Server.Services.DataExplorerPolicyParts;

/// <summary>A masked or dropped column a SQL query names, and whether every mention is a plain item of the outer select list.</summary>
internal sealed record MaskedReference(string Name, bool Plain);

/// <summary>The answer of <see cref="SqlMasks.MaskedScan"/>.</summary>
internal sealed record MaskedScanResult(List<MaskedReference> References, string? Refused);

/// <summary>The masked and dropped column checks of SQL.</summary>
internal static class SqlMasks
{
    private static readonly string[] PlainNext = [",", "FROM", ";"];

    /// <summary>
    /// The masked or dropped columns a SQL query names, each with whether every mention, under every reading, is a plain
    /// item of the outer select list (<c>SELECT email</c>, <c>SELECT u.email,</c>): outside parentheses, before the first
    /// <c>FROM</c>, followed by <c>,</c>, <c>FROM</c> or the end, in a query without <c>UNION</c>/<c>EXCEPT</c>/<c>INTERSECT</c>/<c>MINUS</c>.
    /// <c>Refused</c> refuses the query outright: a whole row used as a value (Postgres <c>SELECT u FROM users u</c>,
    /// <c>row_to_json(u)</c>) or a Unicode-escaped name.
    /// </summary>
    internal static MaskedScanResult MaskedScan(DataExplorerProviderOptions options, string query, List<SqlToken>[]? tokenSets = null, IReadOnlySet<string>? knownColumns = null, IReadOnlySet<string>? parameterNames = null)
    {
        var patterns = Patterns.ColumnPatternsOf(options).All;
        if (patterns.Size == 0 || options.Language != DataExplorerLanguage.Sql) return new MaskedScanResult([], null);
        if (HasUnicodeIdentifier(query)) return new MaskedScanResult([], Limits.UnicodeIdentifierMessage);
        // A text the grammar models is read by the grammar (SqlRestricted); the walk below reads the statements it does not model
        var modelled = SqlRestricted.MaskCheck(options, query, knownColumns, parameterNames);
        // A text the grammar could not follow names no columns it can list: the walk below reads the names it can (the result check needs them)
        if (modelled is not null && !modelled.Grammar) return new MaskedScanResult(modelled.References, modelled.Error);
        // folded name (JsText.FoldName), as first written, every mention plain
        var found = new Dictionary<string, MaskedReference>(StringComparer.Ordinal);
        var order = new List<string>();
        // PostgreSQL reads `row.name` as a function call of the row: a source of that dialect, or of none known
        var postgresRows = options.Dialect is null or DataExplorerDialect.Postgres;
        foreach (var tokens in tokenSets ?? TokenSetsOf(query))
        {
            var walk = SqlObjects.Walk(tokens);
            // `x IN users` (SQLite) reads a whole table as a value: the rows of a masked table in a membership test
            if (walk.InTables.Count > 0) return new MaskedScanResult([], Limits.WholeRowMessage($"IN {tokens[walk.InTables[0] + 1].Raw}"));
            var keywords = IsTsqlTokens(tokens) ? SqlLists.SqlKeywordsTsql : SqlLists.SqlKeywords;
            var setOperation = tokens.Any(t => t.Kind == SqlTokenKind.Word && SqlLists.SetOperations.Contains(t.Value));
            var depth = 0;
            var inSelectList = false;
            for (var i = 0; i < tokens.Count; i++)
            {
                var t = tokens[i];
                if (t.Kind == SqlTokenKind.Punct && t.Value == "(")
                {
                    depth++;
                    continue;
                }
                if (t.Kind == SqlTokenKind.Punct && t.Value == ")")
                {
                    depth--;
                    continue;
                }
                if (t.Kind == SqlTokenKind.Punct && t.Value == ";")
                {
                    inSelectList = false;
                    continue;
                }
                if (depth == 0 && t.Kind == SqlTokenKind.Word && (t.Value == "SELECT" || t.Value == "FROM"))
                {
                    inSelectList = t.Value == "SELECT";
                }
                if (walk.Defined.Contains(i) || t.Kind == SqlTokenKind.Punct || (t.Kind == SqlTokenKind.Word && keywords.Contains(t.Value))) continue;
                var next = At(tokens, i + 1);
                // A qualifier (`u.`) or a function (`upper(`)
                if ((next is { Kind: SqlTokenKind.Punct } && next.Value == "(") || IsQualifierDot(tokens, i + 1)) continue;
                var prev = At(tokens, i - 1);
                var qualified = IsQualifierDot(tokens, i - 1);
                if (!qualified && walk.RowNames.Contains(JsText.AsciiLower(t.Raw)))
                {
                    return new MaskedScanResult([], Limits.WholeRowMessage(t.Raw));
                }
                // PostgreSQL functional notation: `u.quote_literal` is `quote_literal(u)`, the whole row as text, when `quote_literal` is no column of `u`
                if (qualified && postgresRows && i >= 2 && IsNameToken(tokens[i - 2]) && walk.RowNames.Contains(JsText.AsciiLower(tokens[i - 2].Raw)) && !patterns.MatchesColumnName(t.Raw))
                {
                    if (knownColumns is not null ? !knownColumns.Contains(JsText.FoldName(t.Raw)) : SqlLists.SqlRowFunctionsPostgres.Contains(JsText.AsciiLower(t.Raw)))
                    {
                        return new MaskedScanResult([], Limits.WholeRowMessage($"{tokens[i - 2].Raw}.{t.Raw}"));
                    }
                }
                if (!patterns.MatchesColumnName(t.Raw)) continue;
                var k = qualified && i >= 2 && tokens[i - 2].Kind != SqlTokenKind.Punct ? i - 2 : i;
                var before = k >= 1 ? tokens[k - 1].Value : null;
                var plain =
                    depth == 0 &&
                    inSelectList &&
                    !setOperation &&
                    before is not null &&
                    SqlLists.SelectItemBefore.Contains(before) &&
                    // Nothing between the name and what ends the item: no string or number alias (`email 'x'`: SQL Server, MySQL and SQLite read it as `email AS x`), none before it (`'x' email` names a literal `email`; after `TOP 5` a number is no alias)
                    !t.LiteralNext &&
                    (!t.LiteralBefore || before == "TOP") &&
                    (next is null || PlainNext.Contains(next.Value));
                var key = JsText.FoldName(t.Raw);
                if (found.TryGetValue(key, out var seen)) found[key] = new MaskedReference(seen.Name, seen.Plain && plain);
                else
                {
                    found[key] = new MaskedReference(t.Raw, plain);
                    order.Add(key);
                }
            }
        }
        return new MaskedScanResult(order.Select(k => found[k]).ToList(), null);
    }

    internal static string? StatisticsError(List<SqlToken>[] tokenSets)
    {
        foreach (var tokens in tokenSets)
        {
            for (var i = 0; i < tokens.Count; i++)
            {
                var t = tokens[i];
                if (t.Kind == SqlTokenKind.Punct) continue;
                var name = JsText.AsciiLower(t.Raw);
                if (SqlLists.SqlStatisticsCatalogs.Contains(name)) return $"This source masks columns: {name} is not available";
                if (t.Kind == SqlTokenKind.Word && t.Value == "DBCC" && IsWord(At(tokens, i + 1), "SHOW_STATISTICS"))
                {
                    return "This source masks columns: DBCC SHOW_STATISTICS is not available";
                }
            }
        }
        return null;
    }

    // ── Structure that renames or copies masked columns ─────────────

    /// <summary>
    /// Why a SQL text is refused on a source with masks or drops for a shape that moves a masked column's values under
    /// another name or into another table without naming it (the mask works by result column name, so a text that changes
    /// the names defeats it): a column alias list; <c>*</c> in any branch of a set operation, in a subquery, a CTE body or a
    /// derived table, and as a whole row inside a cast, <c>ROW(...)</c> or a JSON or string function (<c>*</c> is allowed only in
    /// the select list of the outermost query that is no set operation, inside <c>EXISTS (...)</c> and directly inside
    /// <c>COUNT(...)</c>); SQL Server <c>FOR XML</c> and <c>FOR JSON</c>; <c>SELECT ... INTO</c> and <c>CREATE TABLE|VIEW ... AS SELECT</c>.
    /// </summary>
    internal static string? MaskStructureError(List<SqlToken>[] tokenSets)
    {
        foreach (var tokens in tokenSets)
        {
            var error = MaskStructureIn(tokens);
            if (error is not null) return error;
        }
        return null;
    }

    private sealed record Opener(string? Opener1, string? Before);

    private static string? MaskStructureIn(List<SqlToken> tokens)
    {
        if (SqlObjects.Walk(tokens).AliasLists)
        {
            return Limits.MaskedRefusal("a column alias list (`AS t(a, b)`, `WITH x(a, b) AS`; rename columns in the select list with AS instead)");
        }
        // For each open parenthesis: the word before it and the word before that
        var stack = new List<Opener>();
        Opener? lastClose = null;
        string? first = null;
        var setOperation = false;
        var starAtTop = false;
        var insertSeen = false;
        var definition = false;
        string? WordBefore(int i) => At(tokens, i) is { Kind: SqlTokenKind.Word } t ? t.Value : null;
        string? EndStatement()
        {
            var error =
                setOperation && starAtTop
                    ? Limits.MaskedRefusal("`*` in a set operation (UNION, INTERSECT, EXCEPT, MINUS; name the columns in every branch instead)")
                    : null;
            first = null;
            setOperation = false;
            starAtTop = false;
            insertSeen = false;
            definition = false;
            stack.Clear();
            return error;
        }
        for (var i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            if (t.Kind == SqlTokenKind.Punct)
            {
                if (t.Value == "(")
                {
                    stack.Add(new Opener(WordBefore(i - 1), WordBefore(i - 2)));
                }
                else if (t.Value == ")")
                {
                    if (stack.Count > 0)
                    {
                        lastClose = stack[^1];
                        stack.RemoveAt(stack.Count - 1);
                    }
                    else
                    {
                        lastClose = null;
                    }
                }
                else if (t.Value == ";")
                {
                    var error = EndStatement();
                    if (error is not null) return error;
                }
                else if (t.Value == "*" && IsStarItem(tokens, i, lastClose))
                {
                    var error = StarAt(stack);
                    if (error is not null) return error;
                    if (stack.Count == 0) starAtTop = true;
                }
                continue;
            }
            if (t.Kind != SqlTokenKind.Word) continue;
            first ??= t.Value;
            var depth = stack.Count;
            if (depth == 0)
            {
                if (SqlLists.SetOperations.Contains(t.Value)) setOperation = true;
                else if (t.Value == "INSERT" || t.Value == "MERGE" || t.Value == "REPLACE" || t.Value == "UPSERT") insertSeen = true;
            }
            if (t.Value == "FOR" && (IsWord(At(tokens, i + 1), "XML") || IsWord(At(tokens, i + 1), "JSON")))
            {
                return Limits.MaskedRefusal($"FOR {tokens[i + 1].Value} (select the columns and read the rows as they are)");
            }
            if (t.Value == "INTO" && depth == 0 && !insertSeen && (first == "SELECT" || first == "WITH" || first == "TABLE"))
            {
                return Limits.MaskedRefusal("SELECT ... INTO (it copies the values under new names; read them with a plain SELECT)");
            }
            if ((first == "CREATE" || first == "ALTER") && (t.Value == "TABLE" || t.Value == "VIEW")) definition = true;
            if (definition && (t.Value == "SELECT" || t.Value == "VALUES"))
            {
                return Limits.MaskedRefusal("CREATE TABLE or VIEW ... AS SELECT (it copies the values under new names)");
            }
            // `TABLE t` is `SELECT * FROM t`
            if (t.Value == "TABLE" && IsNameStart(At(tokens, i + 1)) && (i == 0 || IsPunct(At(tokens, i - 1), "(") || IsPunct(At(tokens, i - 1), ";") || SqlLists.SqlStarAfterWords.Contains(WordBefore(i - 1) ?? string.Empty)))
            {
                var error = StarAt(stack);
                if (error is not null) return error;
                if (stack.Count == 0) starAtTop = true;
            }
        }
        return EndStatement();
    }

    private static bool IsNameStart(SqlToken? t) =>
        t is not null && (t.Kind == SqlTokenKind.Ident || (t.Kind == SqlTokenKind.Word && !(t.Tsql ? SqlLists.SqlKeywordsTsql : SqlLists.SqlKeywords).Contains(t.Value)));

    /// <summary>The refusal for a <c>*</c> at this nesting, or null when it is allowed there (the outermost select list, <c>EXISTS (...)</c>, <c>COUNT(...)</c>).</summary>
    private static string? StarAt(List<Opener> stack)
    {
        if (stack.Count == 0) return null;
        var opener = stack[^1].Opener1;
        if (opener == "EXISTS" || opener == "COUNT") return null;
        return Limits.MaskedRefusal("`*` in a subquery, a derived table, a CTE or as a whole row (name the columns; `*` is only read in the select list of the outermost query)");
    }

    /// <summary>Whether the <c>*</c> at <paramref name="i"/> is a select list item (<c>SELECT *</c>, <c>t.*</c>, <c>a, *</c>, <c>TOP 5 *</c>), not a multiplication or <c>COUNT(*)</c>.</summary>
    private static bool IsStarItem(List<SqlToken> tokens, int i, Opener? lastClose)
    {
        var prev = At(tokens, i - 1);
        if (prev is null) return true;
        if (prev.Kind == SqlTokenKind.Punct)
        {
            if (IsQualifierDot(tokens, i - 1) || prev.Value == ",") return true;
            // `SELECT TOP (5) *`, `SELECT DISTINCT ON (a) *`
            if (prev.Value == ")") return lastClose is not null && (lastClose.Opener1 == "TOP" || (lastClose.Opener1 == "ON" && lastClose.Before == "DISTINCT"));
            return false;
        }
        if (prev.Kind != SqlTokenKind.Word) return false;
        return SqlLists.SqlSelectModifiers.Contains(prev.Value) || prev.Value == "TOP" || prev.Value == "PERCENT" || prev.Value == "TIES";
    }
}
