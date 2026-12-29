using System.Text;
using Qodalis.Server.Abstractions.DataExplorer;
using static Qodalis.Server.Services.DataExplorerPolicyParts.SqlLexer;

namespace Qodalis.Server.Services.DataExplorerPolicyParts;

/// <summary>The read-only check of SQL: statement structure, write words, and what reaches outside the database or the transaction.</summary>
internal static class SqlReadOnly
{
    internal static bool StartsWithAny(string name, string[] prefixes)
    {
        foreach (var p in prefixes) if (name.StartsWith(p, StringComparison.Ordinal)) return true;
        return false;
    }

    internal static bool IsQueryTextFunction(string name) =>
        SqlLists.SqlQueryTextFunctionSet.Contains(name) || StartsWithAny(name, SqlLists.SqlQueryTextFunctionPrefixes);

    internal static bool IsOutsideFunction(string name) =>
        SqlLists.SqlOutsideFunctionSet.Contains(name) || StartsWithAny(name, SqlLists.SqlOutsideFunctionPrefixes);

    internal static bool IsBareProcedure(string name) =>
        SqlLists.SqlBareProcedureSet.Contains(name) || name.StartsWith("xp_", StringComparison.Ordinal) || name.StartsWith("sp_oa", StringComparison.Ordinal);

    /// <summary>Whether a source of this dialect is read as T-SQL: SQL Server, and a source whose dialect is not known (it may be SQL Server).</summary>
    internal static bool IsTransactSql(DataExplorerDialect? dialect) => dialect is null or DataExplorerDialect.Mssql;

    /// <summary>
    /// The server words refused for a dialect by the name heuristic (<see cref="IsNameUse"/>): <c>USE</c> and <c>KILL</c> for MySQL, none else. SQL Server and an
    /// unknown dialect are not here: their reserved words are refused by <see cref="TsqlReservedHit"/>, with no name heuristic.
    /// </summary>
    internal static HashSet<string> ServerWordsFor(DataExplorerDialect? dialect) =>
        dialect == DataExplorerDialect.Mysql ? SqlLists.SqlServerWordsMysql : SqlLists.NoWords;

    /// <summary>The words a read starts with for a dialect: <c>SELECT</c> and <c>WITH</c> for SQL Server, the wider set otherwise (also when the dialect is not known).</summary>
    internal static HashSet<string> ReadStartsFor(DataExplorerDialect? dialect) =>
        dialect == DataExplorerDialect.Mssql ? SqlLists.SqlReadStartsMssql : SqlLists.SqlReadStarts;

    /// <summary>The index of the first token that is no opening parenthesis: <c>(SELECT 1) UNION (SELECT 2)</c> starts with its first word.</summary>
    internal static int LeadingWordIndex(List<SqlToken> tokens)
    {
        var i = 0;
        while (IsPunct(At(tokens, i), "(")) i++;
        return i;
    }

    /// <summary>The tokens split at <c>;</c>, the empty parts left out.</summary>
    internal static List<List<SqlToken>> SplitAtSemicolons(List<SqlToken> tokens)
    {
        var parts = new List<List<SqlToken>> { new() };
        foreach (var t in tokens)
        {
            if (IsPunct(t, ";")) parts.Add([]);
            else parts[^1].Add(t);
        }
        return parts.Where(part => part.Count > 0).ToList();
    }

    /// <summary>
    /// Whether the word at <paramref name="i"/> is used as a name (a column, an alias, a qualifier) and so is no statement or
    /// clause, whatever its spelling: after <c>.</c> or <c>AS</c>, after <c>[</c>, as an operand (after <c>SELECT</c>, <c>,</c>,
    /// <c>BY</c>, <c>WHERE</c>, <c>AND</c>, <c>=</c>, ... and no number or string before it), followed by <c>,</c>, <c>)</c>, <c>=</c>, an
    /// operator, <c>.</c>, <c>AS</c>, <c>AND</c>, ... or by <c>FROM</c> (not after <c>DELETE</c>), a MySQL index hint, or <c>SHOW CREATE</c>.
    /// The first word of a statement never is one. The operator words are the ones of the dialect (<c>ILIKE</c> is one for PostgreSQL only: for SQL
    /// Server and an unknown dialect it is a name). It judges words that are NOT reserved on SQL Server; the reserved ones have no name use there
    /// (<see cref="TsqlReservedHit"/>).
    /// </summary>
    internal static bool IsNameUse(List<SqlToken> tokens, int i, DataExplorerDialect? dialect = null) => NameByPrevious(tokens, i, dialect) || NameByNext(tokens, i, dialect);

    /// <summary>The part of <see cref="IsNameUse"/> that reads what comes before the word.</summary>
    internal static bool NameByPrevious(List<SqlToken> tokens, int i, DataExplorerDialect? dialect = null)
    {
        var t = tokens[i];
        var prev = At(tokens, i - 1);
        if (i == 0 || IsPunct(prev, ";")) return false;
        if (IsQualifierDot(tokens, i - 1) || IsWord(prev, "AS") || IsPunct(prev, "[")) return true;
        if (t.Value == "CREATE" && IsWord(prev, "SHOW")) return true;
        if (!t.LiteralBefore)
        {
            if (prev!.Kind == SqlTokenKind.Punct && SqlLists.SqlNameAfterPunctuation.Contains(prev.Value)) return true;
            if (prev.Kind == SqlTokenKind.Word && (IsTransactSql(dialect) ? SqlLists.SqlNameAfterWordsTsql : SqlLists.SqlNameAfterWords).Contains(prev.Value)) return true;
        }
        return false;
    }

    /// <summary>The part of <see cref="IsNameUse"/> that reads what comes after the word.</summary>
    internal static bool NameByNext(List<SqlToken> tokens, int i, DataExplorerDialect? dialect = null)
    {
        var t = tokens[i];
        if (i == 0 || IsPunct(At(tokens, i - 1), ";")) return false;
        var next = At(tokens, i + 1);
        // A number or a string between the word and the next token (`THROW 50000, 'x', 1`, `ATTACH 'x' AS y`) is an argument: no operand
        if (next is not null && !next.LiteralBefore)
        {
            if (next.Kind == SqlTokenKind.Punct && (IsTransactSql(dialect) ? SqlLists.SqlNameBeforePunctuationTsql : SqlLists.SqlNameBeforePunctuation).Contains(next.Value)) return true;
            if (next.Kind == SqlTokenKind.Word)
            {
                if ((IsTransactSql(dialect) ? SqlLists.SqlNameBeforeWordsTsql : SqlLists.SqlNameBeforeWords).Contains(next.Value)) return true;
                if (next.Value == "FROM" && t.Value != "DELETE") return true;
                // USE INDEX (i), USE KEY FOR JOIN (i)
                if (t.Value == "USE" && (next.Value == "INDEX" || next.Value == "KEY") && (IsPunct(At(tokens, i + 2), "(") || IsWord(At(tokens, i + 2), "FOR"))) return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Whether the <c>EXEC</c>/<c>EXECUTE</c> word at <paramref name="i"/> is <c>EXECUTE AS LOGIN = '...'</c>, <c>EXECUTE AS USER = '...'</c>,
    /// <c>EXECUTE AS 'name'</c>, <c>EXECUTE AS CALLER|SELF|OWNER</c> (SQL Server: the later statements run as another login
    /// or user). <c>SELECT execute AS user FROM t</c> is a column with an alias and is not one.
    /// </summary>
    internal static bool IsExecuteAs(List<SqlToken> tokens, int i)
    {
        var asToken = At(tokens, i + 1);
        if (!IsWord(asToken, "AS")) return false;
        if (asToken!.StringNext) return true;
        var kind = At(tokens, i + 2);
        if (kind is null || kind.Kind != SqlTokenKind.Word) return false;
        if (kind.Value == "LOGIN" || kind.Value == "USER") return IsPunct(At(tokens, i + 3), "=");
        if (kind.Value == "CALLER" || kind.Value == "SELF" || kind.Value == "OWNER")
        {
            var after = At(tokens, i + 3);
            return !(IsPunct(after, ",") || IsPunct(after, ")") || IsWord(after, "FROM"));
        }
        return false;
    }

    /// <summary>
    /// Whether the <c>EXEC</c>/<c>EXECUTE</c> word at <paramref name="i"/> runs something rather than names a column or alias, for the dialects where it can be a name
    /// (PostgreSQL, MySQL, SQLite; on SQL Server and for an unknown dialect <c>EXEC</c> is reserved and every one is a call): it starts a statement,
    /// stands in an <c>INSERT ... EXEC</c> (depth 0 of a statement that starts with <c>INSERT</c>), or is followed by what a call is
    /// followed by: <c>(</c>, <c>@</c>, a string, a quoted name, or a name that is no clause word. <paramref name="first"/> is the first token of the statement.
    /// </summary>
    internal static bool IsExecCall(List<SqlToken> tokens, int i, SqlToken? first, int depth)
    {
        var prev = At(tokens, i - 1);
        if (i == 0 || IsPunct(prev, ";")) return true;
        if (depth == 0 && IsWord(first, "INSERT")) return true;
        if (IsQualifierDot(tokens, i - 1) || IsWord(prev, "AS")) return false;
        if (tokens[i].StringNext) return true;
        var next = At(tokens, i + 1);
        if (next is null) return false;
        // A call is followed by `(`, `@`, `#` (a temporary procedure), a string or a name; an operator, a comma or a closing parenthesis shows a column
        if (next.Kind == SqlTokenKind.Punct) return !SqlLists.SqlNotACallPunctuation.Contains(next.Value) || (next.Value == "." && IsPunct(At(tokens, i + 2), "."));
        if (next.Kind == SqlTokenKind.Ident) return true;
        if (next.Value == "N" && next.StringNext) return true;
        return !SqlLists.SqlNotACallNext.Contains(next.Value);
    }

    /// <summary>
    /// The refusal for a text that holds a character no database reads the same way outside strings, quoted names and comments (a
    /// Unicode space, a zero-width character, a control character, a fullwidth form: SQL Server skips many as white space, MySQL and
    /// PostgreSQL read them as part of a name, and which one holds depends on the connection's character set), naming it and where it is; null when none.
    /// </summary>
    internal static string? UnclassifiedError(IEnumerable<List<SqlToken>> tokenSets, string prefix, DataExplorerDialect? dialect)
    {
        var found = UnclassifiedCharacterOf(tokenSets, dialect);
        return found is null
            ? null
            : $"{prefix}: the text holds {DescribeUnclassified(found.Value)}, which databases read differently; use plain spaces and ASCII punctuation outside strings and quoted names";
    }

    /// <summary>
    /// The refusal, on a source that restricts what it shows, for a name written with characters that normalise (Unicode NFKC,
    /// <c>string.Normalize(NormalizationForm.FormKC)</c> through <see cref="JsText.Normalize"/>) to another string: a fullwidth <c>ｅｍａｉｌ</c>, a ligature,
    /// the long s <c>ſ</c>, the Kelvin sign. SQL Server (width-insensitive collations) and MySQL (some collations) resolve such a name to the plain one,
    /// so a name check by spelling would not see it. Null when none.
    /// </summary>
    internal static string? LookAlikeNameError(IEnumerable<List<SqlToken>> tokenSets, string prefix)
    {
        foreach (var tokens in tokenSets)
        {
            foreach (var t in tokens)
            {
                if (t.Kind == SqlTokenKind.Punct || JsText.IsAscii(t.Raw)) continue;
                var normalized = JsText.Normalize(t.Raw, NormalizationForm.FormKC);
                if (normalized != t.Raw) return $"{prefix}: the name {Slice(t.Raw)} is written with characters that look like others ({Slice(normalized)}); write it the plain way";
            }
        }
        return null;
    }

    private static string Slice(string text) => text.Length <= 40 ? text : text[..40];

    /// <summary>
    /// Whether the <c>FETCH</c> at <paramref name="i"/> pages a read, by the grammar <c>[OFFSET n ROW[S]] FETCH {NEXT|FIRST} n ROW[S] ONLY|WITH TIES</c>: <c>NEXT</c> or <c>FIRST</c>
    /// follows (and not <c>FROM</c>: <c>FETCH NEXT FROM cursor</c> is a cursor statement), and a <c>ROW</c>/<c>ROWS</c> followed by <c>ONLY</c> or <c>WITH</c> ends the count at
    /// the same parenthesis depth, within a few tokens. The <c>OFFSET</c> is required by SQL Server (the text is a syntax error there without it, so
    /// nothing runs) and optional in standard SQL, PostgreSQL, Oracle and DB2: <c>FETCH FIRST 10 ROWS ONLY</c> stays a read for a source of unknown dialect.
    /// </summary>
    private static bool FetchPagesRead(List<SqlToken> tokens, int i)
    {
        if (!(IsWord(At(tokens, i + 1), "NEXT") || IsWord(At(tokens, i + 1), "FIRST")) || IsWord(At(tokens, i + 2), "FROM")) return false;
        var depth = 0;
        for (var k = i + 2; k < tokens.Count && k <= i + 64; k++)
        {
            var t = tokens[k];
            if (IsPunct(t, "(")) depth++;
            else if (IsPunct(t, ")")) depth--;
            else if (depth == 0 && (IsWord(t, "FROM") || IsWord(t, "INTO"))) return false;
            else if (depth == 0 && (IsWord(t, "ROW") || IsWord(t, "ROWS"))) return IsWord(At(tokens, k + 1), "ONLY") || IsWord(At(tokens, k + 1), "WITH");
        }
        return false;
    }

    /// <summary>
    /// Whether the <c>MERGE</c> at <paramref name="i"/> is a join hint, the one place a reserved write word stands in a read: <c>INNER|LEFT|RIGHT|FULL [OUTER] MERGE JOIN</c>, or
    /// <c>MERGE JOIN</c> and <c>MERGE UNION</c> right inside the parentheses of an <c>OPTION (...)</c> list.
    /// </summary>
    private static bool MergeIsHint(List<SqlToken> tokens, int i, int depth, List<string?> openers)
    {
        var prev = At(tokens, i - 1);
        var next = At(tokens, i + 1);
        if (IsWord(next, "JOIN"))
        {
            if (prev is { Kind: SqlTokenKind.Word } && (prev.Value is "INNER" or "LEFT" or "RIGHT" or "FULL")) return true;
            if (IsWord(prev, "OUTER") && At(tokens, i - 2) is { Kind: SqlTokenKind.Word } before && (before.Value is "LEFT" or "RIGHT" or "FULL")) return true;
        }
        return depth > 0 && openers.Count > 0 && openers[^1] == "OPTION" && (IsWord(next, "JOIN") || IsWord(next, "UNION")) && (IsPunct(prev, "(") || IsPunct(prev, ","));
    }

    /// <summary>
    /// The first token of one statement (the tokens between <c>;</c>) that is a T-SQL RESERVED word of <paramref name="anyDepth"/> (at any parenthesis depth) or of
    /// <paramref name="topLevel"/> (at the top level), counted from the token at <paramref name="from"/>. SQL Server never takes a reserved word as an unquoted name, and one
    /// starts the next statement right after a complete select item or table reference with no <c>;</c> (<c>SELECT 1 ilike DROP TABLE t</c>,
    /// <c>SELECT 1 x COMMIT</c>, <c>SELECT 1 KILL 53</c>, <c>SELECT 1 DELETE ..t</c>, <c>SELECT 1 eSELECT 2</c>; all verified on SQL Server), so there is NO name
    /// rule here: no operand, alias, <c>AS</c> or <c>.</c> exception. The grammar exceptions are exactly: <c>OFFSET ... ROWS FETCH {NEXT|FIRST} ... ROWS ONLY</c>,
    /// <c>CASE ... END</c> (and its <c>ELSE</c>), and <c>MERGE</c> as a join hint (<see cref="MergeIsHint"/>). A word in brackets or quotes is a quoted name,
    /// never a word token. <paramref name="flow"/>: the statement is led by control flow (<c>IF</c>, <c>WHILE</c>, <c>BEGIN</c>, <c>DECLARE</c>, ...), where <c>BEGIN</c> that opens a block,
    /// <c>END</c> and the other flow words are structure; a <c>BEGIN</c> that opens no block (<c>BEGIN TRAN</c>, <c>BEGIN DIALOG</c>), <c>END CONVERSATION</c> and a
    /// <c>FETCH</c> that pages no read are statements even there. One pass, no scan behind a token (the <c>FETCH</c> look-ahead is bounded).
    /// </summary>
    internal static SqlToken? TsqlReservedHit(List<SqlToken> part, HashSet<string> anyDepth, HashSet<string> topLevel, int from, bool flow)
    {
        var depth = 0;
        var openers = new List<string?>();
        var cases = new List<int>();
        for (var i = 0; i < part.Count; i++)
        {
            var t = part[i];
            if (t.Kind == SqlTokenKind.Punct)
            {
                if (t.Value == "(")
                {
                    openers.Add(At(part, i - 1) is { Kind: SqlTokenKind.Word } before ? before.Value : null);
                    depth++;
                }
                else if (t.Value == ")")
                {
                    if (openers.Count > 0) openers.RemoveAt(openers.Count - 1);
                    depth--;
                }
                continue;
            }
            if (t.Kind != SqlTokenKind.Word) continue;
            var v = t.Value;
            if (v == "CASE")
            {
                cases.Add(depth);
                continue;
            }
            if (i < from) continue;
            var top = depth <= 0;
            if (v == "END")
            {
                if (cases.Count > 0 && cases[^1] == depth)
                {
                    cases.RemoveAt(cases.Count - 1);
                    continue;
                }
                if (top && IsWord(At(part, i + 1), "CONVERSATION")) return t;
                if (top && !flow && topLevel.Contains("END")) return t;
                continue;
            }
            if (v == "ELSE")
            {
                if (cases.Count > 0 && cases[^1] == depth) continue;
                if (top && !flow && topLevel.Contains("ELSE")) return t;
                continue;
            }
            if (v == "BEGIN" && flow)
            {
                if (top && !BeginOpensBlock(part, i)) return t;
                continue;
            }
            if (v == "FETCH")
            {
                if (top && topLevel.Contains("FETCH") && !FetchPagesRead(part, i)) return t;
                continue;
            }
            if (v == "MERGE" && MergeIsHint(part, i, depth, openers)) continue;
            // `SHOW CREATE TABLE t` (MySQL; for SQL Server a procedure call with a syntax error: nothing runs): only right behind a leading SHOW
            if (v == "CREATE" && i == from && IsWord(At(part, i - 1), "SHOW")) continue;
            if (anyDepth.Contains(v) || (top && topLevel.Contains(v))) return t;
        }
        return null;
    }

    /// <summary>The reserved words a read may not hold at the top level after its first token (statement starts and control flow).</summary>
    private static readonly HashSet<string> TsqlReadTopLevel = new(SqlLists.SqlTsqlStatementStarts.Concat(SqlLists.SqlTsqlFlowReserved), StringComparer.Ordinal);

    /// <summary>The ones inside a statement led by control flow: <c>DECLARE</c> is structure there, <c>BEGIN</c>/<c>FETCH</c> have their own reading.</summary>
    private static readonly HashSet<string> TsqlFlowTopLevel = new(SqlLists.SqlTsqlStatementStarts.Where(w => w != "DECLARE").Concat(["BEGIN", "FETCH"]), StringComparer.Ordinal);

    private static readonly HashSet<string> NoWordsSet = new(StringComparer.Ordinal);

    /// <summary>Read starts of other databases that SQL Server runs as a procedure call (<c>SHOW @p = 1</c>).</summary>
    private static readonly HashSet<string> NotReadsTsql = new(StringComparer.Ordinal) { "SHOW", "DESCRIBE", "DESC", "EXPLAIN" };

    /// <summary>
    /// Why a read-only SQL text is refused for reaching outside the database or the transaction, over the token sets of
    /// every reading: the functions of the outside lists, <c>INTO OUTFILE</c>, the SQL Server procedures <c>xp_*</c> and
    /// <c>sp_OA*</c>, and the statements that are not transactional (<c>SHUTDOWN</c>, <c>KILL</c>, <c>DBCC</c>,
    /// <c>RECONFIGURE</c>, <c>BACKUP</c>, <c>RESTORE</c>, <c>USE</c>, <c>WAITFOR</c>, <c>CHECKPOINT</c>, <c>EXEC</c>). A name counts as
    /// a function only when a <c>(</c> follows it, a statement word only as a word (never a quoted name). A text with a character no database reads the
    /// same way (<see cref="UnclassifiedError"/>) is refused first.
    /// </summary>
    internal static string? OutsideAccessIn(List<SqlToken>[] tokenSets, string query, DataExplorerDialect? dialect)
    {
        const string prefix = "Read-only source";
        if (HasLoneCarriageReturn(query)) return $"{prefix}: end lines with \\n or \\r\\n";
        // A name written with Unicode escapes would hide a refused function from the check by name
        if (HasUnicodeIdentifier(query)) return $"{prefix}: write names without Unicode escapes (U&\"...\")";
        var unclassified = UnclassifiedError(tokenSets, prefix, dialect);
        if (unclassified is not null) return unclassified;
        var serverWords = ServerWordsFor(dialect);
        foreach (var tokens in tokenSets)
        {
            // SQL Server: the statements that are not transactional, and EXEC, anywhere at the top level (reserved words, no name use), in the tokens of its own reading
            var tsql = IsTransactSql(dialect) && IsTsqlTokens(tokens);
            if (tsql)
            {
                foreach (var part in SplitAtSemicolons(tokens))
                {
                    var hit = TsqlReservedHit(part, NoWordsSet, SqlLists.SqlTsqlServerStarts, 0, true);
                    if (hit is not null) return $"{prefix}: {hit.Value} is not allowed";
                }
            }
            SqlToken? first = null;
            var depth = 0;
            for (var i = 0; i < tokens.Count; i++)
            {
                var t = tokens[i];
                if (t.Kind == SqlTokenKind.Punct)
                {
                    if (t.Value == ";")
                    {
                        first = null;
                        depth = 0;
                    }
                    else if (t.Value == "(")
                    {
                        depth++;
                    }
                    else if (t.Value == ")")
                    {
                        depth--;
                    }
                    continue;
                }
                first ??= t;
                var name = JsText.AsciiLower(t.Raw);
                if (IsBareProcedure(name)) return $"{prefix}: {name} is not allowed";
                var next = At(tokens, i + 1);
                if (IsPunct(next, "(") && IsOutsideFunction(name)) return $"{prefix}: function {name} is not allowed";
                if (t.Kind != SqlTokenKind.Word) continue;
                if (serverWords.Contains(t.Value) && !IsNameUse(tokens, i, dialect)) return $"{prefix}: {t.Value} is not allowed";
                // The sequence advance of SQL Server is not undone by a rollback
                if (t.Value == "NEXT" && IsWord(next, "VALUE") && IsWord(At(tokens, i + 2), "FOR")) return $"{prefix}: NEXT VALUE FOR is not allowed";
                if ((t.Value == "EXEC" || t.Value == "EXECUTE") && !tsql && IsExecCall(tokens, i, first, depth)) return $"{prefix}: {t.Value} is not allowed";
                if (t.Value == "INTO" && (IsWord(next, "OUTFILE") || IsWord(next, "DUMPFILE"))) return $"{prefix}: INTO {next!.Value} is not allowed";
            }
        }
        return null;
    }

    /// <summary>
    /// Why a SQL text is refused on a source with <c>AllowedObjects</c>, <c>MaskColumns</c> or <c>DropColumns</c>: it runs
    /// query text, names objects as strings, or creates a routine whose body the object checks cannot read, holds a character no database
    /// reads the same way (<see cref="UnclassifiedError"/>), or writes a name with look-alike characters (<see cref="LookAlikeNameError"/>).
    /// Over the token sets of every reading: the functions of the query text lists, <c>EXEC</c>/<c>EXECUTE</c>
    /// in every form (on SQL Server and for an unknown dialect every one: it is reserved), and (as statements) <c>DO</c>, <c>CALL</c>, <c>PREPARE</c>,
    /// <c>DEALLOCATE</c>, <c>CREATE</c>/<c>ALTER</c> of a function, procedure, trigger, event or rule. A function name counts only
    /// when a <c>(</c> follows it and a statement word only at the start of a statement, so a column called <c>prepare</c> or <c>do</c> is no hit.
    /// </summary>
    internal static string? QueryTextIn(List<SqlToken>[] tokenSets, string query, DataExplorerDialect? dialect = null)
    {
        const string prefix = "This source restricts objects or columns";
        if (HasLoneCarriageReturn(query)) return $"{prefix}: end lines with \\n or \\r\\n";
        if (HasUnicodeIdentifier(query)) return $"{prefix}: write names without Unicode escapes (U&\"...\")";
        var unclassified = UnclassifiedError(tokenSets, prefix, dialect);
        if (unclassified is not null) return unclassified;
        var lookAlike = LookAlikeNameError(tokenSets, prefix);
        if (lookAlike is not null) return lookAlike;
        foreach (var tokens in tokenSets)
        {
            var tsql = IsTransactSql(dialect) && IsTsqlTokens(tokens);
            SqlToken? first = null;
            var depth = 0;
            for (var i = 0; i < tokens.Count; i++)
            {
                var t = tokens[i];
                if (t.Kind == SqlTokenKind.Punct)
                {
                    if (t.Value == ";")
                    {
                        first = null;
                        depth = 0;
                    }
                    else if (t.Value == "(")
                    {
                        depth++;
                    }
                    else if (t.Value == ")")
                    {
                        depth--;
                    }
                    continue;
                }
                var atStart = first is null;
                first ??= t;
                var name = JsText.AsciiLower(t.Raw);
                if (IsBareProcedure(name)) return $"{prefix}: {name} is not allowed";
                if (IsPunct(At(tokens, i + 1), "(") && IsQueryTextFunction(name)) return $"{prefix}: function {name} is not allowed";
                // A definition (a default, a check, a generated column, an index expression) runs its functions on every write
                // or read of the table: the functions that reach outside are refused there too (`DEFAULT nextval('s')` is how a
                // sequence is used, and stays)
                if (IsPunct(At(tokens, i + 1), "(") && IsOutsideFunction(name) && name != "nextval" && name != "setval" && (IsWord(first, "CREATE") || IsWord(first, "ALTER")))
                {
                    return $"{prefix}: function {name} is not allowed in a definition";
                }
                if (t.Kind != SqlTokenKind.Word) continue;
                if (atStart && SqlLists.SqlTextStatementWords.Contains(t.Value)) return $"{prefix}: {t.Value} is not allowed";
                if ((t.Value == "EXEC" || t.Value == "EXECUTE") && (tsql || IsExecCall(tokens, i, first, depth)))
                {
                    var calleeToken = At(tokens, i + 1);
                    var callee = calleeToken is null || calleeToken.Kind == SqlTokenKind.Punct ? null : JsText.AsciiLower(calleeToken.Raw);
                    return callee is not null && IsBareProcedure(callee)
                        ? $"{prefix}: {callee} is not allowed"
                        : $"{prefix}: {t.Value} of query text is not allowed";
                }
                if ((t.Value == "CREATE" || t.Value == "ALTER") &&
                    (atStart ? StartsRoutine(tokens.GetRange(i, Math.Min(SqlLists.RoutineHeadTokens, tokens.Count - i))) : RoutineFollows(tokens, i)))
                {
                    return $"{prefix}: {t.Value} of a routine is not allowed";
                }
            }
        }
        return null;
    }

    /// <summary>Whether <c>CREATE</c>/<c>ALTER</c> at <paramref name="i"/>, not at the start of a statement, is followed (after <c>OR REPLACE</c>/<c>OR ALTER</c>) by a routine word.</summary>
    internal static bool RoutineFollows(List<SqlToken> tokens, int i)
    {
        var k = i + 1;
        if (IsWord(At(tokens, k), "OR") && (IsWord(At(tokens, k + 1), "REPLACE") || IsWord(At(tokens, k + 1), "ALTER"))) k += 2;
        var u = At(tokens, k);
        return u is not null && u.Kind == SqlTokenKind.Word && SqlLists.SqlRoutineWords.Contains(u.Value);
    }

    internal static string? ReadOnlyError(string query, DataExplorerDialect? dialect = null)
    {
        if (HasLoneCarriageReturn(query)) return "Read-only source: end lines with \\n or \\r\\n";
        // A name written with Unicode escapes would hide a refused function from the check by name
        if (HasUnicodeIdentifier(query)) return "Read-only source: write names without Unicode escapes (U&\"...\")";
        var tokenSets = TokenSetsOf(query);
        var unclassified = UnclassifiedError(tokenSets, "Read-only source", dialect);
        if (unclassified is not null) return unclassified;
        foreach (var tokens in tokenSets)
        {
            var error = ReadOnlyStructureError(tokens, dialect);
            if (error is not null) return error;
            // SQL Server runs a statement after a read with no `;` (`SELECT 1 DISABLE TRIGGER t ON x`): one that is no read is refused
            var hidden = IsTransactSql(dialect) ? HiddenStatementStart(tokens, dialect) : null;
            if (hidden is not null) return $"Read-only source: {JsText.AsciiUpper(hidden.Raw)} is not allowed";
        }
        return OutsideAccessIn(tokenSets, query, dialect);
    }

    /// <summary>
    /// The statement structure a read-only source needs: one statement, starting with a read (<c>SELECT</c> or <c>WITH</c> for SQL Server; leading
    /// parentheses are skipped: <c>(SELECT 1) UNION (SELECT 2)</c>), holding no write word. For SQL Server and an unknown dialect the reserved write
    /// words (<c>INSERT</c>, <c>DROP</c>, <c>SET</c>, <c>INTO</c>, <c>COMMIT</c>, ...) have no name use (<see cref="TsqlReservedHit"/>); the other write words (<c>LOCK</c>, <c>REPLACE</c>, ...)
    /// and every word of the other dialects keep the name rules of <see cref="IsNameUse"/>.
    /// </summary>
    internal static string? ReadOnlyStructureError(List<SqlToken> tokens, DataExplorerDialect? dialect = null)
    {
        var nonEmpty = SplitAtSemicolons(tokens);
        if (nonEmpty.Count != 1) return "Read-only source: run one statement at a time";
        var statement = nonEmpty[0];
        var lead = LeadingWordIndex(statement);
        var first = At(statement, lead);
        if (first is null || first.Kind != SqlTokenKind.Word || !ReadStartsFor(dialect).Contains(first.Value))
        {
            return dialect == DataExplorerDialect.Mssql
                ? "Read-only source: only SELECT or WITH queries are allowed"
                : "Read-only source: only SELECT, WITH, EXPLAIN, SHOW, DESCRIBE, VALUES or TABLE queries are allowed";
        }
        // The T-SQL rules judge the tokens of the SQL Server reading only: the server reads its own text that way (a `[use]` is a quoted name there)
        var tsql = IsTransactSql(dialect) && IsTsqlTokens(tokens);
        // Not known to be SQL Server: T-SQL runs `SHOW @p = 1` as `EXEC SHOW @p = 1`, a call of a procedure named SHOW. No other database has a statement
        // of that shape (a variable right behind the word), so it is refused; the plain `SHOW TABLES` of MySQL stays a read
        if (dialect is null && tsql && NotReadsTsql.Contains(first.Value) && IsPunct(At(statement, lead + 1), "@")) return "Read-only source: a call of a procedure is not allowed";
        if (tsql)
        {
            var hit = TsqlReservedHit(statement, SqlLists.SqlTsqlWriteWords, TsqlReadTopLevel, lead + 1, false);
            if (hit is not null) return $"Read-only source: {hit.Value} is not allowed";
        }
        // A source that is SQL Server reads its text the SQL Server way only: the words of the other readings (where `[use]` is a `[`, a word and a `]`) are no statement
        // there, and the write words that are no T-SQL word (`LOCK`, `PRAGMA`, `ATTACH`, `VACUUM`, `UPSERT`, `REPLACE` ...) are plain names, none of them starts a statement there
        if (dialect == DataExplorerDialect.Mssql) return null;
        for (var i = 0; i < statement.Count; i++)
        {
            var t = statement[i];
            if (t.Kind != SqlTokenKind.Word || !SqlLists.SqlWriteWords.Contains(t.Value)) continue;
            // Judged above, with no name use
            if (tsql && SqlLists.SqlTsqlWriteWords.Contains(t.Value)) continue;
            if (SqlLists.SqlFunctionWords.Contains(t.Value) && At(statement, i + 1)?.Value == "(") continue;
            // A column, an alias or a qualified name called `lock`, `set`, `grant`, ...; `SHOW CREATE TABLE t` reads
            if (IsNameUse(statement, i, dialect)) continue;
            return $"Read-only source: {t.Value} is not allowed";
        }
        return null;
    }

    /// <summary>What right after a word shows it is an operand, in T-SQL: an operator, a comma, a closing bracket, a dot (not <c>::</c> and <c>?</c>, which are PostgreSQL's).</summary>
    private static readonly HashSet<string> OperandFollowers = new(StringComparer.Ordinal) { ",", ")", "]", "}", "=", "<", ">", "|", "&", "^", "~", "!", ".", "%", "/" };

    /// <summary>
    /// Whether a T-SQL statement word that is NOT reserved (<see cref="SqlLists.SqlTsqlContextualWords"/>: <c>DISABLE</c>, <c>ENABLE</c>, <c>RECEIVE</c>, <c>SEND</c>, <c>GET</c>, <c>MOVE</c>,
    /// <c>THROW</c>, ...), standing at the top level after a read, is used as a NAME: only (a) right after a qualifying <c>.</c> (<see cref="IsQualifierDot"/>), (b)
    /// right after <c>AS</c> or <c>[</c>, (c) as an operand (after <c>SELECT</c>, <c>,</c>, <c>BY</c>, <c>WHERE</c>, an operator, ... with no literal between), or (d) as the alias of
    /// a select item or table reference: it follows a complete operand (a name, a quoted name, <c>)</c> or a literal) and what follows can only continue
    /// the select (the end of the text, <c>;</c>, <c>,</c>, <c>)</c> or a word of <see cref="SqlLists.SqlAfterAliasWordsTsql"/>) with no literal after it. Anything else
    /// (<c>SELECT 1 x DISABLE TRIGGER ALL ON t</c>, <c>SELECT 1 send ON CONVERSATION @h</c>) is the statement; when undecidable it is one. The operator words are
    /// the T-SQL ones: <c>ILIKE</c> is a name there and shows nothing.
    /// </summary>
    internal static bool StatementWordIsName(List<SqlToken> tokens, int i)
    {
        var t = tokens[i];
        var prev = At(tokens, i - 1);
        var next = At(tokens, i + 1);
        if (i == 0 || IsPunct(prev, ";")) return false;
        if (IsQualifierDot(tokens, i - 1) || IsWord(prev, "AS") || IsPunct(prev, "[")) return true;
        if (!t.LiteralBefore)
        {
            if (prev!.Kind == SqlTokenKind.Punct && SqlLists.SqlNameAfterPunctuation.Contains(prev.Value)) return true;
            if (prev.Kind == SqlTokenKind.Word && SqlLists.SqlNameAfterWordsTsql.Contains(prev.Value)) return true;
        }
        var completes = t.LiteralBefore || prev!.Kind == SqlTokenKind.Ident || (prev.Kind == SqlTokenKind.Punct && prev.Value == ")") || (prev.Kind == SqlTokenKind.Word && !SqlLists.SqlNameAfterWordsTsql.Contains(prev.Value));
        // A word an operator, a comma or a closing parenthesis follows is an operand (`WHERE use = 1`, `f(use)`, `use.x`); `-`, `+` and `*` are
        // not here: `KILL -2` is a statement. A literal after the word (`KILL 53`) is no operand.
        if (!t.LiteralNext && next is { Kind: SqlTokenKind.Punct } && OperandFollowers.Contains(next.Value)) return true;
        // A statement that is complete with no argument is read as that statement at the end of a read; `SEND ON CONVERSATION` is SEND's own syntax
        if (SqlLists.SqlCompleteAloneWords.Contains(t.Value) || (t.Value == "SEND" && IsWord(next, "ON"))) return false;
        if (!completes || t.LiteralNext) return false;
        return next is null || IsPunct(next, ";") || IsPunct(next, ",") || IsPunct(next, ")") || (next.Kind == SqlTokenKind.Word && SqlLists.SqlAfterAliasWordsTsql.Contains(next.Value));
    }

    /// <summary>
    /// The T-SQL statement hidden in a text: a token that starts a statement the text does not account for as part of a read.
    /// SQL Server runs a statement after another with no <c>;</c> between them, so <c>SELECT * FROM t KILL 53</c> is two statements. For each
    /// statement (the tokens between <c>;</c>): a first word that is no read start (<c>SELECT</c>/<c>WITH</c> for SQL Server, the wider set for an unknown
    /// dialect), no control flow and no write is not provably a read and is the hit (<c>DISABLE</c>, <c>RECEIVE</c>, <c>LISTEN</c>, a name, ...); after a read
    /// every reserved statement word and control-flow word at the top level is a hit with no name rule (<see cref="TsqlReservedHit"/>); after control flow
    /// (<c>IF</c>, <c>WHILE</c>, <c>BEGIN</c>, <c>DECLARE</c>, <c>SET</c>, ...) the reserved statement words are, with <c>BEGIN</c> that opens a block, <c>END</c> and <c>FETCH</c> that pages
    /// a read as structure; and the unreserved statement words (<see cref="SqlLists.SqlTsqlContextualWords"/>) are, unless used as a name
    /// (<see cref="StatementWordIsName"/>). A statement led by a write word is a write already. Returns the token, so the caller can say which.
    /// </summary>
    internal static SqlToken? HiddenStatementStart(List<SqlToken> tokens, DataExplorerDialect? dialect = null)
    {
        // Only SQL Server runs a statement after another with no `;`, and it reads its text as the SQL Server reading does
        if (!IsTsqlTokens(tokens)) return null;
        var readStarts = ReadStartsFor(dialect);
        foreach (var part in SplitAtSemicolons(tokens))
        {
            var lead = LeadingWordIndex(part);
            var t = At(part, lead);
            if (t is null) continue;
            if (t.Kind != SqlTokenKind.Word) return t;
            bool flow;
            if (IsWord(t, "END") && IsWord(At(part, lead + 1), "CONVERSATION")) return t;
            if (readStarts.Contains(t.Value)) flow = false;
            else if (t.Value == "BEGIN" ? BeginOpensBlock(part, lead) : SqlLists.SqlTsqlFlowWords.Contains(t.Value)) flow = true;
            else if (SqlLists.SqlWriteWords.Contains(t.Value) || SqlLists.SqlKindByWord.ContainsKey(t.Value)) continue;
            else return t;
            var reserved = TsqlReservedHit(part, NoWordsSet, flow ? TsqlFlowTopLevel : TsqlReadTopLevel, lead + 1, flow);
            if (reserved is not null) return reserved;
            var depth = 0;
            for (var i = lead + 1; i < part.Count; i++)
            {
                var u = part[i];
                if (IsPunct(u, "(")) depth++;
                else if (IsPunct(u, ")")) depth--;
                else if (u.Kind == SqlTokenKind.Word && depth <= 0 && SqlLists.SqlTsqlContextualWords.Contains(u.Value) && !StatementWordIsName(part, i)) return u;
            }
        }
        return null;
    }
}
