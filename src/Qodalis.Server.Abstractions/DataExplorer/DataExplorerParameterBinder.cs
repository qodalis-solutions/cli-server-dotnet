using System.Collections;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Qodalis.Server.Abstractions.DataExplorer;

/// <summary>How a SQL driver takes parameters: <c>$1, $2…</c> (PostgreSQL), <c>@name</c> by name (SQL Server, SQLite), <c>?</c> (MySQL).</summary>
public enum SqlParameterStyle
{
    /// <summary><c>$1, $2…</c>; the same name reuses its number.</summary>
    Dollar,

    /// <summary><c>?</c>, the value repeated per occurrence.</summary>
    Question,

    /// <summary><c>@name</c> stays; the values are by the names the SQL uses.</summary>
    Named,
}

/// <summary>A query with its placeholders rewritten for a driver.</summary>
public sealed class BoundSqlQuery
{
    /// <summary>The rewritten SQL.</summary>
    public required string Sql { get; init; }

    /// <summary><see cref="SqlParameterStyle.Dollar"/> and <see cref="SqlParameterStyle.Question"/>: the values in placeholder order.</summary>
    public required IReadOnlyList<object?> Values { get; init; }

    /// <summary><see cref="SqlParameterStyle.Named"/>: the values by the names the SQL uses (<c>ids_0</c>… for an array).</summary>
    public required IReadOnlyDictionary<string, object?> NamedValues { get; init; }

    /// <summary>
    /// The names the statement declares or assigns itself (<c>DECLARE @x</c>, <c>SET @x = 1</c>, <c>@x := 1</c>), as the SQL writes
    /// them first. They are not parameters: the SQL keeps them as they are and no value is bound.
    /// </summary>
    public IReadOnlyList<string> Declared { get; init; } = [];

    /// <summary>The supplied parameters that name a declared variable, as the caller wrote them: their value is not used.</summary>
    public IReadOnlyList<string> Ignored { get; init; } = [];
}

/// <summary>A name the query uses has no value (<see cref="DataExplorerErrorCodes.MissingParameter"/>).</summary>
public sealed class MissingParameterException(string parameter)
    : DataExplorerException($"Missing parameter: @{parameter}", DataExplorerErrorCodes.MissingParameter)
{
    /// <summary>The name without the <c>@</c>.</summary>
    public string Parameter { get; } = parameter;
}

/// <summary>
/// Binds <c>@name</c> parameters of a SQL query to a driver's placeholders (the contract the three servers share:
/// <c>2026-12-19-reports-param-binding-vectors.json</c>).
/// <para>
/// <c>@name</c> (<c>[A-Za-z_][A-Za-z0-9_]*</c>) outside single-quoted strings, quoted identifiers (<c>"x"</c>, <c>`x`</c>, and
/// <c>[x]</c> for <see cref="SqlParameterStyle.Named"/>), <c>--</c> and <c>/* */</c> comments (and MySQL's <c>#</c>, PostgreSQL's
/// <c>$$…$$</c>) is a parameter; <c>@@x</c> (SQL Server variables) and a <c>@</c> that is not followed by a name are left alone.
/// The quoting follows the style: <c>Dollar</c> reads PostgreSQL (<c>E'…'</c> strings take backslashes, nested comments),
/// <c>Question</c> MySQL (backslash escapes, <c>"…"</c> strings), <c>Named</c> SQL Server and SQLite (<c>[x]</c> identifiers).
/// </para>
/// <para>
/// An array value expands to a comma list (<c>IN (@ids)</c> becomes <c>IN ($1, $2, $3)</c>; for <c>Named</c>:
/// <c>@ids_0, @ids_1, …</c>); an empty array becomes <c>NULL</c>, so <c>IN (NULL)</c> matches nothing. Values nothing uses
/// are ignored. <see cref="JsonElement"/> values (what a JSON body holds) become plain .NET values.
/// </para>
/// <para>
/// A name the statement declares or assigns itself (<see cref="DeclaredNames"/>: <c>DECLARE @x int</c>, <c>SET @x = 1</c>,
/// <c>SELECT @x := 1</c>) is its own variable, not a parameter: it stays in the SQL as written, needs no value, and a value supplied
/// for it is not used (<see cref="BoundSqlQuery.Ignored"/>, <see cref="IgnoredParameterMessages"/>). Names compare without regard to
/// case; PostgreSQL (<see cref="SqlParameterStyle.Dollar"/>) has none.
/// </para>
/// </summary>
public static class DataExplorerParameterBinder
{
    private static readonly Regex DollarQuote = new(@"^\$(?:[A-Za-z_][A-Za-z0-9_]*)?\$", RegexOptions.Compiled);

    /// <summary>Whether <paramref name="parameters"/> holds something to bind (a query without parameters runs untouched).</summary>
    public static bool HasParameters(IReadOnlyDictionary<string, object?>? parameters) => parameters is { Count: > 0 };

    /// <summary>
    /// Binds <paramref name="parameters"/> into <paramref name="query"/>. This is the signature of the first release, kept so a provider
    /// compiled against it still runs: it forwards to the overload that also takes the names declared by an earlier statement.
    /// </summary>
    /// <exception cref="MissingParameterException">A name the query uses has no value (<c>null</c> is a value).</exception>
    public static BoundSqlQuery Bind(string query, IReadOnlyDictionary<string, object?>? parameters, SqlParameterStyle style) =>
        Bind(query, parameters, style, null);

    /// <summary>
    /// Binds <paramref name="parameters"/> into <paramref name="query"/>, with the names an earlier statement of the script declared
    /// (<paramref name="declared"/>) counted as the statement's own variables.
    /// </summary>
    /// <exception cref="MissingParameterException">A name the query uses has no value (<c>null</c> is a value).</exception>
    public static BoundSqlQuery Bind(string query, IReadOnlyDictionary<string, object?>? parameters, SqlParameterStyle style, IEnumerable<string>? declared)
    {
        var own = DeclaredNames(query, style);
        var ownKeys = own.Concat(declared ?? []).Select(n => n.ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);
        var postgres = style == SqlParameterStyle.Dollar;
        var mysql = style == SqlParameterStyle.Question;
        var sqlServer = style == SqlParameterStyle.Named;
        var values = new List<object?>();
        var named = new Dictionary<string, object?>(StringComparer.Ordinal);
        var numbers = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        // The cast of a PostgreSQL placeholder that holds an exact numeric, by placeholder number
        var casts = new Dictionary<int, string>();
        var sql = query;
        var output = new StringBuilder(sql.Length + 16);
        var i = 0;

        object? ValueOf(string name)
        {
            if (parameters == null || !parameters.TryGetValue(name, out var value)) throw new MissingParameterException(name);
            return Normalize(value);
        }

        while (i < sql.Length)
        {
            var c = sql[i];
            var next = i + 1 < sql.Length ? sql[i + 1] : '\0';
            var end = -1;

            if (c == '\'') end = SkipQuoted(sql, i, '\'', mysql);
            else if (c == '"') end = SkipQuoted(sql, i, '"', mysql);
            else if (c == '`') end = SkipQuoted(sql, i, '`', false);
            else if (c == '[' && sqlServer) end = SkipBracket(sql, i);
            else if (c == '-' && next == '-') end = LineEnd(sql, i);
            else if (c == '#' && mysql) end = LineEnd(sql, i);
            else if (c == '/' && next == '*') end = SkipBlockComment(sql, i, postgres || sqlServer);
            else if (postgres && (c == 'E' || c == 'e') && next == '\'' && !(i > 0 && IsNamePart(sql[i - 1])))
            {
                end = SkipQuoted(sql, i + 1, '\'', true);
            }
            else if (postgres && c == '$')
            {
                var tag = DollarQuote.Match(sql.Substring(i, Math.Min(64, sql.Length - i)));
                if (tag.Success && !(i > 0 && IsNamePart(sql[i - 1])))
                {
                    var close = sql.IndexOf(tag.Value, i + tag.Length, StringComparison.Ordinal);
                    end = close < 0 ? sql.Length : close + tag.Length;
                }
            }
            else if (c == '@')
            {
                if (next == '@')
                {
                    // SQL Server variable (@@ROWCOUNT): left alone
                    var j = i + 2;
                    while (j < sql.Length && IsNamePart(sql[j])) j++;
                    end = j;
                }
                else if (IsNameStart(next) && !(i > 0 && IsNamePart(sql[i - 1])))
                {
                    var j = i + 2;
                    while (j < sql.Length && IsNamePart(sql[j])) j++;
                    var name = sql.Substring(i + 1, j - i - 1);
                    if (ownKeys.Contains(name.ToLowerInvariant()))
                    {
                        // The statement's own variable: left as it is
                        output.Append(sql, i, j - i);
                        i = j;
                        continue;
                    }
                    var value = ValueOf(name);
                    var items = value as List<object?>;
                    if (style == SqlParameterStyle.Dollar)
                    {
                        if (!numbers.TryGetValue(name, out var list))
                        {
                            list = [];
                            foreach (var item in items ?? [value])
                            {
                                values.Add(item is ExactNumeric exact ? exact.Text : item);
                                list.Add(values.Count);
                                if (item is ExactNumeric number) casts[values.Count] = number.Integer && number.FitsInt64 ? "::int8" : "::numeric";
                            }
                            numbers[name] = list;
                        }
                        output.Append(list.Count > 0 ? string.Join(", ", list.Select(n => "$" + n + (casts.TryGetValue(n, out var cast) ? cast : string.Empty))) : "NULL");
                    }
                    else if (style == SqlParameterStyle.Question)
                    {
                        if (items != null)
                        {
                            output.Append(items.Count == 0 ? "NULL" : string.Join(", ", items.Select(QuestionOf)));
                            values.AddRange(items.Select(TextOf));
                        }
                        else
                        {
                            output.Append(QuestionOf(value));
                            values.Add(TextOf(value));
                        }
                    }
                    else if (items != null)
                    {
                        if (items.Count == 0) output.Append("NULL");
                        else
                        {
                            output.Append(string.Join(", ", items.Select((item, n) => NamedOf($"{name}_{n}", item))));
                            for (var n = 0; n < items.Count; n++) named[$"{name}_{n}"] = TextOf(items[n]);
                        }
                    }
                    else
                    {
                        output.Append(NamedOf(name, value));
                        named[name] = TextOf(value);
                    }
                    i = j;
                    continue;
                }
                else end = i + 1;
            }

            if (end >= 0)
            {
                output.Append(sql, i, end - i);
                i = end;
            }
            else
            {
                output.Append(c);
                i++;
            }
        }

        var ignored = (parameters?.Keys ?? Enumerable.Empty<string>()).Where(k => ownKeys.Contains(k.ToLowerInvariant())).ToList();
        return new BoundSqlQuery { Sql = output.ToString(), Values = values, NamedValues = named, Declared = own, Ignored = ignored };
    }

    /// <summary>MySQL's placeholder for a value: an exact numeric is cast, so the comparison is exact and not floating point.</summary>
    private static string QuestionOf(object? value) => value is not ExactNumeric number
        ? "?"
        : number.Integer && number.FitsInt64 ? "CAST(? AS SIGNED)" : $"CAST(? AS DECIMAL(65,{Math.Min(number.Scale, 30)}))";

    /// <summary>SQL Server's placeholder for a value: an exact numeric is cast from the text the driver sends.</summary>
    private static string NamedOf(string name, object? value) => value is not ExactNumeric number
        ? "@" + name
        : number.Integer && number.FitsInt64 ? $"CAST(@{name} AS bigint)" : $"CAST(@{name} AS decimal(38,{number.Scale}))";

    /// <summary>The value to hand to the driver: an exact numeric travels as its text.</summary>
    private static object? TextOf(object? value) => value is ExactNumeric number ? number.Text : value;

    // ── Names the statement declares itself ─────────────────────────

    private static readonly HashSet<string> StatementWords = new(
        "SELECT SET INSERT UPDATE DELETE MERGE EXEC EXECUTE IF ELSE WHILE BEGIN END RETURN PRINT WITH DECLARE CREATE ALTER DROP TRUNCATE THROW RAISERROR USE GO OPEN CLOSE FETCH DEALLOCATE FOR CALL PREPARE WAITFOR BACKUP RESTORE".Split(' '),
        StringComparer.Ordinal);

    private static readonly HashSet<string> SetEndWords = new(StatementWords.Concat(["FROM", "WHERE", "OUTPUT", "OPTION", "ORDER", "LIMIT"]), StringComparer.Ordinal);

    private static readonly HashSet<string> SelectEndWords = new(
        StatementWords.Concat(["FROM", "WHERE", "GROUP", "HAVING", "ORDER", "UNION", "INTERSECT", "EXCEPT", "INTO", "OPTION", "LIMIT", "OFFSET", "WINDOW"]),
        StringComparer.Ordinal);

    private static readonly HashSet<string> SelectPrefixWords = new(["ALL", "DISTINCT", "TOP", "PERCENT", "TIES"], StringComparer.Ordinal);

    private static readonly HashSet<string> AssignOperators = new(["=", ":=", "+=", "-=", "*=", "/=", "%=", "&=", "^=", "|="], StringComparer.Ordinal);

    private static readonly HashSet<string> OperatorPairs = new([":=", "+=", "-=", "*=", "/=", "%=", "&=", "^=", "|=", "<=", ">=", "<>", "!="], StringComparer.Ordinal);

    private readonly record struct Token(string Kind, string Text);

    /// <summary>
    /// The tokens of a statement for the declared-name reading: words, <c>@name</c> variables, numbers, operators and punctuation.
    /// Strings, quoted identifiers and comments are skipped by the binder's own rules (a string is one <c>str</c> token, a comment none).
    /// </summary>
    private static List<Token> Tokens(string sql, SqlParameterStyle style)
    {
        var mysql = style == SqlParameterStyle.Question;
        var sqlServer = style == SqlParameterStyle.Named;
        var n = sql.Length;
        var tokens = new List<Token>();
        var i = 0;
        while (i < n)
        {
            var c = sql[i];
            var next = i + 1 < n ? sql[i + 1] : '\0';
            var end = -1;
            var comment = false;
            if (c == '\'') end = SkipQuoted(sql, i, '\'', mysql);
            else if (c == '"') end = SkipQuoted(sql, i, '"', mysql);
            else if (c == '`') end = SkipQuoted(sql, i, '`', false);
            else if (c == '[' && sqlServer) end = SkipBracket(sql, i);
            else if (c == '-' && next == '-') (end, comment) = (LineEnd(sql, i), true);
            else if (c == '#' && mysql) (end, comment) = (LineEnd(sql, i), true);
            else if (c == '/' && next == '*') (end, comment) = (SkipBlockComment(sql, i, sqlServer), true);
            if (end >= 0)
            {
                if (!comment) tokens.Add(new Token("str", sql[i..end]));
                i = end;
                continue;
            }
            if (IsJsSpace(c)) i++;
            else if (c == '@')
            {
                if (next == '@')
                {
                    var j = i + 2;
                    while (j < n && IsNamePart(sql[j])) j++;
                    tokens.Add(new Token("sysvar", sql[i..j]));
                    i = Math.Max(j, i + 2);
                }
                else if (IsNameStart(next) && !(i > 0 && IsNamePart(sql[i - 1])))
                {
                    var j = i + 2;
                    while (j < n && IsNamePart(sql[j])) j++;
                    tokens.Add(new Token("var", sql[(i + 1)..j]));
                    i = j;
                }
                else
                {
                    tokens.Add(new Token("punct", "@"));
                    i++;
                }
            }
            else if (IsNameStart(c))
            {
                var j = i + 1;
                while (j < n && IsNamePart(sql[j])) j++;
                tokens.Add(new Token("word", sql[i..j]));
                i = j;
            }
            else if (c >= '0' && c <= '9')
            {
                var j = i + 1;
                while (j < n && (IsLetterOrNumberUnit(sql[j]) || sql[j] == '.')) j++;
                tokens.Add(new Token("num", sql[i..j]));
                i = j;
            }
            else if (i + 1 < n && OperatorPairs.Contains(sql.Substring(i, 2)))
            {
                tokens.Add(new Token("op", sql.Substring(i, 2)));
                i += 2;
            }
            else if ("=+-*/%&|^<>!:~".Contains(c))
            {
                tokens.Add(new Token("op", c.ToString()));
                i++;
            }
            else
            {
                tokens.Add(new Token("punct", c.ToString()));
                i++;
            }
        }
        return tokens;
    }

    /// <summary>
    /// The <c>@name</c> variables a statement (or a whole script) declares or assigns itself, in order of first appearance, as the SQL
    /// writes them. Such a name is the statement's own variable, not a parameter. Only the styles that read <c>@name</c>
    /// (<see cref="SqlParameterStyle.Named"/>: T-SQL and SQLite; <see cref="SqlParameterStyle.Question"/>: MySQL) have any; PostgreSQL has none.
    /// <para>
    /// A name is declared or assigned by one of these, wherever it stands in the text (names compare without regard to case):
    /// </para>
    /// <list type="number">
    /// <item><description>T-SQL <c>DECLARE</c>: the name that follows <c>DECLARE</c> and each one that follows a comma at the list's own parenthesis depth (<c>DECLARE @a int, @b int = @p</c>). The list ends at <c>;</c> or at a word that starts another statement (<c>SELECT</c>, <c>SET</c>, <c>FOR</c>, <c>END</c> outside a <c>CASE</c>, ...).</description></item>
    /// <item><description><c>SET</c>: an item of the <c>SET</c> list that starts with the name followed by an assignment operator (<c>=</c>, <c>:=</c>, <c>+=</c>, <c>-=</c>, <c>*=</c>, <c>/=</c>, <c>%=</c>, <c>&amp;=</c>, <c>^=</c>, <c>|=</c>): <c>SET @a = 1, @b = 2</c>, <c>UPDATE t SET @v = col</c>. The list ends at <c>;</c>, at <c>FROM</c>, <c>WHERE</c>, <c>OUTPUT</c>, <c>OPTION</c>, <c>ORDER</c>, <c>LIMIT</c> or at a word that starts another statement.</description></item>
    /// <item><description>T-SQL <c>SELECT</c>: an item of the select list that starts with the name followed by an assignment operator (<c>SELECT @a = 1, @b = col FROM t</c>); <c>ALL</c>, <c>DISTINCT</c> and <c>TOP n [PERCENT] [WITH TIES]</c> may come first. The list ends at <c>;</c>, <c>FROM</c>, <c>WHERE</c>, <c>GROUP</c>, <c>HAVING</c>, <c>ORDER</c>, <c>UNION</c>, <c>INTERSECT</c>, <c>EXCEPT</c>, <c>INTO</c>, <c>OPTION</c>, <c>LIMIT</c>, <c>OFFSET</c>, <c>WINDOW</c> or a word that starts another statement. (In MySQL <c>SELECT @x = 1</c> is a comparison, so this rule is T-SQL's only.)</description></item>
    /// <item><description>MySQL <c>:=</c>: any name directly followed by <c>:=</c> (<c>SELECT @n := @n + 1</c>).</description></item>
    /// <item><description><c>INTO</c>: the names of the list that follows <c>INTO</c> (<c>SELECT 1 INTO @a, @b</c>, <c>FETCH c INTO @a, @b</c>).</description></item>
    /// </list>
    /// <para>
    /// Parentheses nest: a <c>SET</c> or <c>SELECT</c> inside <c>( ... )</c> does not end or start a list of the outer one, and the items of a
    /// list are found only at the depth where the list began. A name in <c>@@name</c> is a system variable and never a parameter.
    /// </para>
    /// </summary>
    /// <param name="query">The statement or the script.</param>
    /// <param name="style">The style of the driver, which says which dialect the text is read as.</param>
    public static IReadOnlyList<string> DeclaredNames(string query, SqlParameterStyle style)
    {
        var tsql = style == SqlParameterStyle.Named;
        var mysql = style == SqlParameterStyle.Question;
        if (!(tsql || mysql)) return [];
        var tokens = Tokens(query, style);
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        var order = new List<string>();

        void Add(string name)
        {
            var key = name.ToLowerInvariant();
            if (found.TryAdd(key, name)) order.Add(key);
        }

        bool Assigns(int index) => index + 1 < tokens.Count && tokens[index + 1].Kind == "op" && AssignOperators.Contains(tokens[index + 1].Text);
        bool WithTies(int index) => index + 1 < tokens.Count && AsciiUpper(tokens[index + 1].Text) == "TIES";

        var depth = 0;
        string? mode = null;
        var modeDepth = 0;
        var expectItem = false;
        var prefix = false;
        var cases = 0;
        for (var index = 0; index < tokens.Count; index++)
        {
            var token = tokens[index];
            if (token is { Kind: "punct", Text: "(" })
            {
                depth++;
                continue;
            }
            if (token is { Kind: "punct", Text: ")" })
            {
                depth--;
                continue;
            }
            var upper = token.Kind == "word" ? AsciiUpper(token.Text) : string.Empty;
            if (mode != null && depth == modeDepth)
            {
                if (token is { Kind: "punct", Text: ";" })
                {
                    mode = null;
                    cases = 0;
                }
                else if (upper == "CASE") cases++;
                else if (upper == "END" && cases > 0) cases--;
                else if (upper.Length > 0 && cases == 0 && !(mode == "select" && prefix && (SelectPrefixWords.Contains(upper) || (upper == "WITH" && WithTies(index)))))
                {
                    var ends = mode == "declare" ? StatementWords : mode == "set" ? SetEndWords : SelectEndWords;
                    if (ends.Contains(upper))
                    {
                        mode = null;
                        cases = 0;
                    }
                }
            }
            if (upper == "INTO")
            {
                var j = index + 1;
                while (j < tokens.Count && tokens[j].Kind == "var")
                {
                    Add(tokens[j].Text);
                    if (j + 1 < tokens.Count && tokens[j + 1] is { Kind: "punct", Text: "," }) j += 2;
                    else break;
                }
            }
            if (token.Kind == "var" && mysql && index + 1 < tokens.Count && tokens[index + 1] is { Kind: "op", Text: ":=" }) Add(token.Text);
            if (mode != null && depth > modeDepth && upper is "DECLARE" or "SET" or "SELECT")
            {
                // A statement inside parentheses (a subquery) does not start a list of its own
                continue;
            }
            if (upper == "DECLARE" && tsql)
            {
                (mode, modeDepth, expectItem, prefix, cases) = ("declare", depth, true, false, 0);
                continue;
            }
            if (upper == "SET")
            {
                (mode, modeDepth, expectItem, prefix, cases) = ("set", depth, true, false, 0);
                continue;
            }
            if (upper == "SELECT" && tsql)
            {
                (mode, modeDepth, expectItem, prefix, cases) = ("select", depth, true, true, 0);
                continue;
            }
            if (mode == null || depth != modeDepth) continue;
            if (token is { Kind: "punct", Text: "," })
            {
                (expectItem, prefix) = (true, false);
                continue;
            }
            if (!expectItem) continue;
            if (mode == "select" && prefix && (SelectPrefixWords.Contains(upper) || token.Kind == "num" || (upper == "WITH" && WithTies(index)))) continue;
            if (token.Kind == "var" && (mode == "declare" || Assigns(index))) Add(token.Text);
            (expectItem, prefix) = (false, false);
        }
        return order.Select(k => found[k]).ToList();
    }

    /// <summary>
    /// The messages for the supplied parameters that name a variable the statement declares or assigns itself: one per name, in the
    /// order the statement first writes it. Their values are not used (see <see cref="Bind"/>).
    /// </summary>
    /// <param name="query">The statement or the script.</param>
    /// <param name="parameters">The parameters the caller supplied.</param>
    /// <param name="style">The style of the driver.</param>
    public static IReadOnlyList<string> IgnoredParameterMessages(string query, IReadOnlyDictionary<string, object?>? parameters, SqlParameterStyle style)
    {
        if (!HasParameters(parameters)) return [];
        var supplied = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var key in parameters!.Keys) supplied[key.ToLowerInvariant()] = key;
        return DeclaredNames(query, style)
            .Where(name => supplied.ContainsKey(name.ToLowerInvariant()))
            .Select(name => $"The value given for @{supplied[name.ToLowerInvariant()]} is not used: the statement declares or assigns @{name} itself.")
            .ToList();
    }

    /// <summary>JSON values as plain .NET values; arrays (not strings or bytes) as <c>List&lt;object?&gt;</c>.</summary>
    public static object? Normalize(object? value)
    {
        switch (value)
        {
            case null: return null;
            case JsonElement element: return FromJson(element);
            case string or byte[]: return value;
            case IDictionary: return value;
            case IEnumerable sequence: return sequence.Cast<object?>().Select(Normalize).ToList();
            default: return value;
        }
    }

    private static object? FromJson(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.String => element.GetString(),
        JsonValueKind.Number => element.TryGetInt64(out var l) ? l : element.TryGetDecimal(out var d) ? d : element.GetDouble(),
        JsonValueKind.Array => element.EnumerateArray().Select(FromJson).ToList(),
        _ => element.GetRawText(),
    };

    /// <summary>
    /// ASCII-only upper-casing for keyword comparison (Node <c>asciiUpper</c>): <c>ToUpperInvariant</c> folds <c>ı</c>, <c>ſ</c>, the Kelvin sign and the ligatures to ASCII letters,
    /// which are ordinary letters of a name to every database.
    /// </summary>
    internal static string AsciiUpper(string text)
    {
        var chars = text.ToCharArray();
        for (var i = 0; i < chars.Length; i++) if (chars[i] >= 'a' && chars[i] <= 'z') chars[i] = (char)(chars[i] - 32);
        return new string(chars);
    }

    /// <summary>JavaScript's <c>\s</c> (what the binder's tokenizer reads as white space): not U+0085 or U+001C to U+001F, which <c>char.IsWhiteSpace</c> counts, and U+FEFF, which it does not.</summary>
    private static bool IsJsSpace(char c)
    {
        if (c <= 0x20) return c == 0x20 || (c >= 0x09 && c <= 0x0d);
        return c == 0xa0 || c == 0x1680 || (c >= 0x2000 && c <= 0x200a) || c == 0x2028 || c == 0x2029 || c == 0x202f || c == 0x205f || c == 0x3000 || c == 0xfeff;
    }

    /// <summary>Whether one UTF-16 unit is in <c>[\p{L}\p{N}]</c> (JavaScript's <c>/[\p{L}\p{N}]/u.test(sql[j])</c>; a lone surrogate half is neither).</summary>
    private static bool IsLetterOrNumberUnit(char c) => char.GetUnicodeCategory(c) is
        System.Globalization.UnicodeCategory.UppercaseLetter or System.Globalization.UnicodeCategory.LowercaseLetter or System.Globalization.UnicodeCategory.TitlecaseLetter
        or System.Globalization.UnicodeCategory.ModifierLetter or System.Globalization.UnicodeCategory.OtherLetter or System.Globalization.UnicodeCategory.DecimalDigitNumber
        or System.Globalization.UnicodeCategory.LetterNumber or System.Globalization.UnicodeCategory.OtherNumber;

    private static bool IsNameStart(char c) => c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or '_';

    private static bool IsNamePart(char c) => IsNameStart(c) || c is >= '0' and <= '9';

    private static int LineEnd(string sql, int i)
    {
        var end = sql.IndexOf('\n', i);
        return end < 0 ? sql.Length : end;
    }

    /// <summary>The index after the <paramref name="quote"/>-delimited text starting at <paramref name="i"/> (a doubled quote is an escape; <paramref name="backslash"/> also escapes).</summary>
    private static int SkipQuoted(string sql, int i, char quote, bool backslash)
    {
        var j = i + 1;
        while (j < sql.Length)
        {
            if (backslash && sql[j] == '\\') j += 2;
            else if (sql[j] == quote && j + 1 < sql.Length && sql[j + 1] == quote) j += 2;
            else if (sql[j] == quote) return j + 1;
            else j++;
        }
        return sql.Length;
    }

    /// <summary>The index after the <c>[name]</c> starting at <paramref name="i"/> (<c>]]</c> is an escape).</summary>
    private static int SkipBracket(string sql, int i)
    {
        var j = i + 1;
        while (j < sql.Length)
        {
            if (sql[j] == ']' && j + 1 < sql.Length && sql[j + 1] == ']') j += 2;
            else if (sql[j] == ']') return j + 1;
            else j++;
        }
        return sql.Length;
    }

    /// <summary>The index after the block comment starting at <paramref name="i"/>; they nest where <paramref name="nested"/>.</summary>
    private static int SkipBlockComment(string sql, int i, bool nested)
    {
        var depth = 0;
        var j = i;
        while (j < sql.Length)
        {
            if (string.CompareOrdinal(sql, j, "/*", 0, 2) == 0 && (nested || depth == 0))
            {
                depth++;
                j += 2;
            }
            else if (string.CompareOrdinal(sql, j, "*/", 0, 2) == 0)
            {
                depth--;
                j += 2;
                if (depth == 0) return j;
            }
            else j++;
        }
        return sql.Length;
    }
}
