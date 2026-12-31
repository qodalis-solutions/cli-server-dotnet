using Qodalis.Server.Abstractions.DataExplorer;
using static Qodalis.Server.Services.DataExplorerPolicyParts.SqlLexer;

namespace Qodalis.Server.Services.DataExplorerPolicyParts;

/// <summary>Splitting a SQL batch into statements, telling what a statement does, and counting the rows a write touches.</summary>
internal static class SqlStatements
{
    /// <summary>
    /// Whether a text read under <paramref name="reading"/> may be T-SQL, whose control flow holds statements a <c>;</c> does not
    /// end: the SQL Server reading, and the standard one (no dialect given).
    /// </summary>
    internal static bool MayBeTransactSql(SqlReading reading) => reading.UnicodeLettersOnly || ReferenceEquals(reading, StandardReading);

    /// <summary>Splits at the <c>;</c> that are outside strings, quoted identifiers and comments under <paramref name="reading"/>; see <see cref="Split"/>.</summary>
    internal static List<string> SplitAs(string query, SqlReading reading)
    {
        var statements = new List<string>();
        var from = 0;
        void Push(int to)
        {
            var statement = JsText.Trim(query.Substring(from, Math.Max(0, to - from)));
            if (statement.Length > 0 && !IsBlank(statement, reading)) statements.Add(statement);
        }
        // MySQL's /*! ... */ is one comment here: its `;` do not split (the checks read its text as MySQL runs it)
        var tokens = Tokenize(query, reading, false);
        var transactSql = MayBeTransactSql(reading);
        var first = 0;
        // Whether the statement so far holds a `BEGIN` that opens a block at depth 0 (kept as the tokens are read, so no token is read twice)
        var block = false;
        var depth = 0;
        for (var i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            if (IsPunct(t, "(")) depth++;
            else if (IsPunct(t, ")")) depth--;
            else if (transactSql && depth == 0 && IsWord(t, "BEGIN") && BeginOpensBlock(tokens, i)) block = true;
            if (!IsPunct(t, ";")) continue;
            // A routine body or a T-SQL block runs to the end of the text: the rest is this one statement
            var head = tokens.GetRange(first, Math.Min(i, first + SqlLists.RoutineHeadTokens) - first);
            if (StartsRoutine(head) || (transactSql && (block || SqlLists.SqlControlFlowWords.Contains(head.Count > 0 && head[0].Kind == SqlTokenKind.Word ? head[0].Value : string.Empty)))) break;
            Push(t.Start);
            from = t.End;
            first = i + 1;
            block = false;
            depth = 0;
        }
        Push(query.Length);
        return statements;
    }

    /// <summary>
    /// Splits a SQL batch at the <c>;</c> that are outside strings, quoted identifiers, comments and (Postgres) dollar
    /// quotes, under the one reading of <paramref name="dialect"/>. Statements are trimmed, keep their own comments and
    /// never include the <c>;</c>; empty ones and ones holding only comments are dropped. SQL Server runs statements without
    /// a <c>;</c> between them: such a chunk stays one element. Once a statement starts with <c>CREATE</c>/<c>ALTER</c> of a
    /// procedure, function, trigger, event, package or rule (also with <c>OR REPLACE</c>, <c>OR ALTER</c>, <c>DEFINER=...</c>,
    /// <c>TEMP</c>) or with a <c>BEGIN</c> that opens a block, the rest of the text is that one statement: its body holds
    /// <c>;</c>. So it is, for SQL Server and when no dialect is given, once a statement starts with <c>IF</c>, <c>WHILE</c>,
    /// <c>DECLARE</c> or <c>TRY</c> or holds a block <c>BEGIN</c> at depth 0. MySQL's <c>/*! ... */</c> stays whole.
    /// </summary>
    internal static List<string> Split(string query, DataExplorerDialect? dialect)
    {
        // A text over the length bound is not read: it stays one statement, and every check refuses it
        if (Limits.QueryTooLong(query)) return [query];
        return SplitAs(query, ReadingFor(dialect));
    }

    /// <summary>The index of the statement after a <c>WITH name [(columns)] AS [[NOT] MATERIALIZED] (...) [, ...]</c> prefix; -1 when it does not read so.</summary>
    internal static int SkipCtes(List<SqlToken> tokens)
    {
        var i = 1;
        if (IsWord(At(tokens, i), "RECURSIVE")) i++;
        // SQL Server: `WITH XMLNAMESPACES (...) SELECT ...`, or followed by `, name AS (...)`
        if (IsWord(At(tokens, 1), "XMLNAMESPACES") && IsPunct(At(tokens, 2), "("))
        {
            i = SkipParentheses(tokens, 2);
            if (i < 0) return -1;
            if (!IsPunct(At(tokens, i), ",")) return i;
            i++;
        }
        for (; ; )
        {
            if (!IsNameToken(At(tokens, i))) return -1;
            i++;
            if (IsPunct(At(tokens, i), "(")) i = SkipParentheses(tokens, i);
            if (i < 0 || !IsWord(At(tokens, i), "AS")) return -1;
            i++;
            if (IsWord(At(tokens, i), "NOT")) i++;
            if (IsWord(At(tokens, i), "MATERIALIZED")) i++;
            if (!IsPunct(At(tokens, i), "(")) return -1;
            i = SkipParentheses(tokens, i);
            if (i < 0) return -1;
            if (!IsPunct(At(tokens, i), ",")) return i;
            i++;
        }
    }

    internal static DataExplorerStatementKind MoreSevere(DataExplorerStatementKind a, DataExplorerStatementKind b) => b > a ? b : a;

    /// <summary>The tokens split at <c>;</c>, the parts with no token left out.</summary>
    internal static List<List<SqlToken>> Parts(List<SqlToken> tokens)
    {
        var parts = new List<List<SqlToken>> { new() };
        foreach (var t in tokens)
        {
            if (IsPunct(t, ";")) parts.Add([]);
            else parts[^1].Add(t);
        }
        return parts.Where(p => p.Count > 0).ToList();
    }

    /// <summary>
    /// Whether the tokens of one statement hold others a <c>;</c> does not end (see <see cref="Split"/>): a routine, a
    /// <c>BEGIN</c> block, or (for a reading that may be T-SQL) a control-flow first word or a block <c>BEGIN</c> at depth 0.
    /// </summary>
    internal static bool HoldsOtherStatements(List<SqlToken> tokens, SqlReading reading)
    {
        if (StartsRoutine(tokens.GetRange(0, Math.Min(SqlLists.RoutineHeadTokens, tokens.Count)))) return true;
        if (!MayBeTransactSql(reading)) return false;
        if (tokens.Count > 0 && tokens[0].Kind == SqlTokenKind.Word && SqlLists.SqlControlFlowWords.Contains(tokens[0].Value)) return true;
        var depth = 0;
        for (var i = 0; i < tokens.Count; i++)
        {
            if (IsPunct(tokens[i], "(")) depth++;
            else if (IsPunct(tokens[i], ")")) depth--;
            else if (depth == 0 && IsWord(tokens[i], "BEGIN") && BeginOpensBlock(tokens, i)) return true;
        }
        return false;
    }

    /// <summary>Whether the tokens at <paramref name="i"/> are a user or local variable name: <c>@</c> with a name written right after it, not <c>@@</c>.</summary>
    private static bool VariableAt(List<SqlToken> part, int i)
    {
        var at = At(part, i);
        var name = At(part, i + 1);
        return IsPunct(at, "@") && name is { Kind: SqlTokenKind.Word or SqlTokenKind.Ident } && name.Start == at!.End;
    }

    /// <summary>
    /// Whether one statement (the tokens between <c>;</c>) only assigns or declares the statement's own variables, which changes no
    /// data and no setting: MySQL <c>SET @x := 2</c>, T-SQL <c>SET @x = 1</c> and <c>DECLARE @x int, @y int = 2</c>. Every item starts
    /// with <c>@name</c> (not <c>@@name</c>, not a setting or <c>GLOBAL</c>), a <c>SET</c> item continues with <c>=</c> or <c>:=</c>,
    /// and no word that starts a statement may stand at the top level of what is assigned (T-SQL runs a statement after another
    /// without a <c>;</c>). The value is read like any other text.
    /// </summary>
    internal static bool IsVariableStatement(List<SqlToken> part)
    {
        var declare = IsWord(At(part, 0), "DECLARE");
        if (!declare && !IsWord(At(part, 0), "SET")) return false;
        var i = 1;
        while (true)
        {
            if (!VariableAt(part, i)) return false;
            i += 2;
            if (!declare)
            {
                if (IsPunct(At(part, i), "=")) i++;
                else if (IsPunct(At(part, i), ":") && IsPunct(At(part, i + 1), "=") && part[i].End == part[i + 1].Start) i += 2;
                else return false;
            }
            var depth = 0;
            for (; i < part.Count; i++)
            {
                var t = part[i];
                if (IsPunct(t, "(")) depth++;
                else if (IsPunct(t, ")") && --depth < 0) return false;
                else if (depth == 0 && IsPunct(t, ",")) break;
                else if (depth == 0 && t.Kind == SqlTokenKind.Word && SqlLists.SqlStatementStartWords.Contains(t.Value)) return false;
            }
            if (depth != 0) return false;
            if (i >= part.Count) return true;
            i++;
        }
    }

    /// <summary>The tokens from <paramref name="i"/> to the next <c>;</c>.</summary>
    private static List<SqlToken> StatementFrom(List<SqlToken> tokens, int i)
    {
        var end = i;
        while (end < tokens.Count && !IsPunct(tokens[end], ";")) end++;
        return tokens.GetRange(i, end - i);
    }

    /// <summary>The most severe kind of anything in a piece of several statements (any write word outside strings and comments counts), read when it holds none.</summary>
    internal static DataExplorerStatementKind MostSevereKind(List<SqlToken> tokens, string statement, DataExplorerDialect? dialect = null)
    {
        var kind = DataExplorerStatementKind.Read;
        // Whether the statement (the part up to the last `;`) holds a SELECT and no INSERT: its INTO then creates a table
        var selectSeen = false;
        var insertSeen = false;
        for (var i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            if (IsPunct(t, ";"))
            {
                selectSeen = false;
                insertSeen = false;
                continue;
            }
            if (t.Kind != SqlTokenKind.Word) continue;
            // A statement of the statement's own variables changes nothing; any other SET (a setting, GLOBAL, ROLE, ...) is a write
            if (t.Value == "SET" && (i == 0 || IsPunct(tokens[i - 1], ";")) && !IsVariableStatement(StatementFrom(tokens, i)))
                kind = MoreSevere(kind, DataExplorerStatementKind.OtherWrite);
            var call = IsPunct(At(tokens, i + 1), "(");
            var hasKind = SqlLists.SqlKindByWord.TryGetValue(t.Value, out var byWord);
            if (hasKind && !(call && (t.Value == "REPLACE" || t.Value == "INSERT" || t.Value == "TRUNCATE")))
            {
                kind = MoreSevere(kind, byWord);
                if (t.Value == "INSERT" || t.Value == "REPLACE") insertSeen = true;
            }
            else if (t.Value == "SELECT")
            {
                selectSeen = true;
            }
            else if (t.Value == "INTO" && selectSeen && !insertSeen)
            {
                kind = MoreSevere(kind, DataExplorerStatementKind.Ddl);
            }
            else if (SqlLists.SqlOtherWriteWords.Contains(t.Value) || (SqlLists.SqlOtherWriteStartWords.Contains(t.Value) && (i == 0 || IsPunct(tokens[i - 1], ";"))))
            {
                kind = MoreSevere(kind, DataExplorerStatementKind.OtherWrite);
            }
        }
        // A statement T-SQL starts with no `;` before it, or one that is no read (`DISABLE TRIGGER`, `RECEIVE`, `LISTEN`, ...): not provably a read
        if (TransactSqlSource(dialect) && SqlReadOnly.HiddenStatementStart(tokens, dialect) is not null) kind = MoreSevere(kind, DataExplorerStatementKind.OtherWrite);
        return SqlReadOnly.OutsideAccessIn([tokens], statement, dialect) is not null ? DataExplorerStatementKind.OtherWrite : kind;
    }

    /// <summary>The kind of a <c>MERGE</c> by its actions: delete over update over insert.</summary>
    internal static DataExplorerStatementKind MergeKind(List<SqlToken> tokens)
    {
        var kind = DataExplorerStatementKind.Insert;
        for (var i = 0; i + 1 < tokens.Count; i++)
        {
            if (!IsWord(tokens[i], "THEN")) continue;
            if (IsWord(tokens[i + 1], "DELETE")) return DataExplorerStatementKind.Delete;
            if (IsWord(tokens[i + 1], "UPDATE")) kind = DataExplorerStatementKind.Update;
        }
        return kind;
    }

    /// <summary>Whether a statement of a source of this dialect (none: any) may be T-SQL, whose statements follow each other with no <c>;</c>.</summary>
    private static bool TransactSqlSource(DataExplorerDialect? dialect) => dialect is null or DataExplorerDialect.Mssql;

    private static DataExplorerStatementKind StatementKindAs(string statement, SqlReading reading, DataExplorerDialect? dialect = null)
    {
        var tokens = Tokenize(statement, reading);
        // A character no database reads the same way (a Unicode space, a zero-width character, a control character, a fullwidth form) outside a string,
        // a quoted name and a comment: what the text does cannot be told, so it is not a read
        if (tokens.Unclassified is not null && (dialect is null || ReadingsFor(dialect).Contains(reading))) return DataExplorerStatementKind.OtherWrite;
        var parts = Parts(tokens);
        // Several statements, a routine or a block in one piece: the most severe kind of anything in it
        if (parts.Count > 1 || (parts.Count == 1 && HoldsOtherStatements(parts[0], reading))) return MostSevereKind(tokens, statement, dialect);
        // The statement itself: blank statements around it (`;; SELECT 1 ;`) are no part of it
        var statementTokens = parts.Count > 0 ? parts[0] : tokens;
        // A read may be written in parentheses: `(SELECT 1) UNION (SELECT 2)`
        var lead = SqlReadOnly.LeadingWordIndex(statementTokens);
        var at = IsWord(At(statementTokens, lead), "WITH") && lead == 0 ? SkipCtes(statementTokens) : lead;
        var first = at < 0 ? null : At(statementTokens, at);
        if (first is null || first.Kind != SqlTokenKind.Word) return DataExplorerStatementKind.OtherWrite;
        // Assigning or declaring the statement's own variables: what its values do is its kind (a read when they only read)
        if (at == 0 && IsVariableStatement(statementTokens)) return MostSevereKind(statementTokens, statement, dialect);
        // MERGE is what its actions do: a `THEN DELETE` deletes, else a `THEN UPDATE` updates, else it inserts
        if (first.Value == "MERGE") return MergeKind(statementTokens);
        if (SqlLists.SqlKindByWord.TryGetValue(first.Value, out var byWord)) return byWord;
        if (!SqlReadOnly.ReadStartsFor(dialect).Contains(first.Value)) return DataExplorerStatementKind.OtherWrite;
        // A read that holds no write word and reaches nowhere outside (the side-effect functions are among them)
        if (SqlReadOnly.ReadOnlyStructureError(tokens, dialect) is null && SqlReadOnly.OutsideAccessIn([tokens], statement, dialect) is null && !(TransactSqlSource(dialect) && SqlReadOnly.HiddenStatementStart(statementTokens, dialect) is not null)) return DataExplorerStatementKind.Read;
        // SELECT ... INTO creates a table
        return first.Value == "SELECT" && tokens.Any(t => IsWord(t, "INTO")) && !tokens.Any(t => IsWord(t, "INSERT"))
            ? DataExplorerStatementKind.Ddl
            : DataExplorerStatementKind.OtherWrite;
    }

    /// <summary>
    /// Under every reading, the most severe kind (a statement a reading hides a write in is that write). With the source's
    /// <paramref name="dialect"/> only what that database can run counts as a statement: the T-SQL rules (a statement after a read with no
    /// <c>;</c>) apply to SQL Server or an unknown dialect, so <c>SELECT 1 open</c> on PostgreSQL or MySQL is a read.
    /// </summary>
    internal static DataExplorerStatementKind StatementKind(string statement, DataExplorerDialect? dialect = null)
    {
        var kind = DataExplorerStatementKind.Read;
        foreach (var reading in Readings) kind = MoreSevere(kind, StatementKindAs(statement, reading, dialect));
        return kind;
    }

    /// <summary>
    /// Whether one SQL statement cannot be undone, or cannot be told to: <c>DROP</c>, <c>TRUNCATE</c>, <c>ALTER</c> with a <c>DROP</c> clause, and
    /// <c>DELETE</c> or <c>UPDATE</c> with no <c>WHERE</c> of its own at the top level (a <c>WHERE</c> inside parentheses is a subquery's). Read under every
    /// reading (<see cref="Readings"/>) as the other checks are, after a <c>WITH</c> prefix: a reading that sees no condition, a character no database reads
    /// the same way, or text that does not start with a statement word counts; so does a second statement start with no <c>;</c> before it where the dialect
    /// allows it (SQL Server, unknown). <c>MERGE</c> and a MySQL executable comment (slash, star, bang) are not told apart: they count too.
    /// </summary>
    internal static bool SqlIrreversible(string statement, DataExplorerDialect? dialect = null)
    {
        if (statement.Contains("/*!", StringComparison.Ordinal) || statement.Contains("/*M!", StringComparison.Ordinal)) return true;
        foreach (var reading in Readings)
        {
            var tokens = Tokenize(statement, reading);
            if (tokens.Unclassified is not null) return true;
            var parts = Parts(tokens);
            if (parts.Count != 1) return true;
            var part = parts[0];
            var lead = SqlReadOnly.LeadingWordIndex(part);
            var at = lead == 0 && IsWord(At(part, lead), "WITH") ? SkipCtes(part) : lead;
            var first = at < 0 ? null : At(part, at);
            if (first is null || first.Kind != SqlTokenKind.Word) return true;
            if (first.Value is "DROP" or "TRUNCATE" or "MERGE") return true;
            // SQL Server (and an unknown dialect) runs a statement that follows another with no `;`: a second statement start inside the text is several statements
            if (SqlReadOnly.IsTransactSql(dialect) && IsTsqlTokens(part))
            {
                var nest = 0;
                for (var i = at + 1; i < part.Count; i++)
                {
                    var t = part[i];
                    if (IsPunct(t, "(")) nest++;
                    else if (IsPunct(t, ")")) nest--;
                    else if (nest == 0 && t.Kind == SqlTokenKind.Word && t.Value is not ("SELECT" or "WITH") && !(t.Value == "SET" && first.Value == "UPDATE")
                             && SqlLists.SqlStatementStartWords.Contains(t.Value)
                             && (!SqlReadOnly.IsNameUse(part, i, dialect) || SqlLists.SqlTsqlReservedWords.Contains(t.Value))) return true;
                }
            }
            if (first.Value == "ALTER")
            {
                if (part.Any(t => IsWord(t, "DROP"))) return true;
                continue;
            }
            if (first.Value is "DELETE" or "UPDATE")
            {
                var depth = 0;
                var where = false;
                for (var i = at + 1; i < part.Count; i++)
                {
                    if (IsPunct(part[i], "(")) depth++;
                    else if (IsPunct(part[i], ")")) depth--;
                    else if (depth == 0 && IsWord(part[i], "WHERE")) where = true;
                }
                if (!where || depth != 0) return true;
            }
        }
        return false;
    }

    internal static DataExplorerWriteEstimate? EstimateAs(string statement, SqlReading reading, DataExplorerDialect? dialect = null)
    {
        var tokens = Tokenize(statement, reading);
        var first = At(tokens, 0);
        if (first is null || first.Kind != SqlTokenKind.Word || tokens.Any(t => IsPunct(t, ";"))) return null;
        // MySQL runs the text of /*! ... */: what it holds is not what the other readings see
        if (statement.Contains("/*!", StringComparison.Ordinal) || statement.Contains("/*M!", StringComparison.Ordinal)) return null;
        var update = first.Value == "UPDATE";
        var i = 1;
        if (!update)
        {
            if (first.Value != "DELETE" || !IsWord(At(tokens, 1), "FROM")) return null;
            i = 2;
        }
        if (!IsNameToken(At(tokens, i))) return null;
        var nameStart = i;
        var parts = new List<string> { tokens[i++].Raw };
        while (IsPunct(At(tokens, i), ".") && IsNameToken(At(tokens, i + 1)))
        {
            parts.Add(tokens[i + 1].Raw);
            i += 2;
        }
        var table = statement[tokens[nameStart].Start..tokens[i - 1].End];
        // UPDATE <table> SET ...; DELETE FROM <table> [WHERE ...]: an alias, a second table or a hint is not an estimate
        if (update ? !IsWord(At(tokens, i), "SET") : i < tokens.Count && !IsWord(At(tokens, i), "WHERE")) return null;
        var depth = 0;
        var lowest = 0;
        SqlToken? where = null;
        var end = statement.Length;
        // The words after the table (after `SET` for an update: that one is the clause) are all read, also behind ORDER BY
        for (var j = update ? i + 1 : i; j < tokens.Count; j++)
        {
            var t = tokens[j];
            if (IsPunct(t, "(")) depth++;
            else if (IsPunct(t, ")")) lowest = Math.Min(lowest, --depth);
            if (depth != 0 || t.Kind != SqlTokenKind.Word) continue;
            if (update && t.Value == "FROM") return null;
            // A word that changes which rows the write touches or starts another statement ends the estimate, unless it stands as
            // a name (`WHERE open = 1`, `AND show`, `limit = 5`): after an operand it never does
            // On SQL Server (and for an unknown dialect) a reserved word is never a name
            if ((SqlLists.SqlEstimateRefused.Contains(t.Value) || SqlLists.SqlStatementStartWords.Contains(t.Value))
                && (!SqlReadOnly.IsNameUse(tokens, j, dialect) || (SqlReadOnly.IsTransactSql(dialect) && IsTsqlTokens(tokens) && SqlLists.SqlTsqlReservedWords.Contains(t.Value)))) return null;
            if (t.Value == "WHERE" && where is null)
            {
                where = t;
            }
            else if (t.Value == "ORDER" && where is not null && end == statement.Length)
            {
                // ORDER BY does not change how many rows match
                end = t.Start;
            }
        }
        // The parentheses of the text balance, and never close more than they opened
        if (depth != 0 || lowest < 0) return null;
        var condition = where is not null ? JsText.Trim(statement.Substring(where.End, Math.Max(0, end - where.End))) : null;
        if (where is not null && string.IsNullOrEmpty(condition)) return null;
        // The condition goes in parentheses on lines of its own: in T-SQL no statement can start inside them, and the newline
        // keeps a trailing `--` comment of the condition from taking the closing one
        return new DataExplorerWriteEstimate(
            string.Join('.', parts),
            $"SELECT COUNT(*) FROM {table}{(condition is not null ? $" WHERE (\n{condition}\n)" : string.Empty)}");
    }

    /// <summary>
    /// The statement as a count of the rows it touches. With a dialect, read as that dialect; without one the estimate must
    /// be the same under every reading. In both cases the statement must be a single statement under every reading, and the
    /// count query a single read under every reading too. The condition goes in parentheses on lines of its own
    /// (<c>SELECT COUNT(*) FROM t WHERE (\n&lt;condition&gt;\n)</c>), so in T-SQL no statement can start inside it and a trailing
    /// <c>--</c> cannot take the closing parenthesis. No estimate when the condition's parentheses do not balance, when it
    /// holds at depth 0 a word that starts a statement, or when it calls a function the outside access check, the query
    /// text check or <c>StatementKind</c> refuses.
    /// </summary>
    internal static DataExplorerWriteEstimate? WriteEstimate(string statement, DataExplorerDialect? dialect)
    {
        foreach (var reading in Readings)
        {
            if (Tokenize(statement, reading).Any(t => IsPunct(t, ";"))) return null;
        }
        DataExplorerWriteEstimate? estimate = null;
        if (dialect is not null)
        {
            estimate = EstimateAs(statement, ReadingFor(dialect), dialect);
        }
        else
        {
            foreach (var reading in Readings)
            {
                var here = EstimateAs(statement, reading, dialect);
                if (here is null || (estimate is not null && (estimate.Object != here.Object || estimate.CountQuery != here.CountQuery))) return null;
                estimate = here;
            }
        }
        if (estimate is null) return null;
        // What is built is checked as a text the database will run: one read, however its quotes and comments are read, that
        // calls nothing that reaches outside, runs query text or writes (the condition runs before anyone confirmed), and whose
        // one pair of parentheses around the condition closes at the very end under every reading
        var countQuery = estimate.CountQuery;
        if (SqlReadOnly.ReadOnlyError(countQuery) is not null) return null;
        var tokenSets = TokenSetsOf(countQuery);
        if (SqlReadOnly.OutsideAccessIn(tokenSets, countQuery, null) is not null || SqlReadOnly.QueryTextIn(tokenSets, countQuery, null) is not null) return null;
        if (StatementKind(countQuery) != DataExplorerStatementKind.Read) return null;
        for (var index = 0; index < Readings.Length; index++)
        {
            if (SplitAs(countQuery, Readings[index]).Count != 1 || !ConditionWrapped(tokenSets[index])) return null;
        }
        return estimate;
    }

    /// <summary>Whether the count query has no condition, or its condition's parentheses (the first <c>WHERE (</c>) open and close at the very end: the last token closes them, and they stay open until then.</summary>
    internal static bool ConditionWrapped(List<SqlToken> tokens)
    {
        // The first WHERE that is followed by an opening parenthesis
        var where = -1;
        for (var i = 0; i < tokens.Count; i++)
        {
            if (IsWord(tokens[i], "WHERE") && IsPunct(At(tokens, i + 1), "("))
            {
                where = i;
                break;
            }
        }
        if (where < 0) return !tokens.Any(t => IsWord(t, "WHERE"));
        var depth = 0;
        for (var i = where + 1; i < tokens.Count; i++)
        {
            if (IsPunct(tokens[i], "(")) depth++;
            else if (IsPunct(tokens[i], ")")) depth--;
            if (depth < 0 || (depth == 0 && i != tokens.Count - 1)) return false;
        }
        return depth == 0 && IsPunct(tokens[^1], ")");
    }
}
