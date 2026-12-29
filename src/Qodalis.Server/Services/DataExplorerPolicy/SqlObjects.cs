using System.Runtime.CompilerServices;
using Qodalis.Server.Abstractions.DataExplorer;
using static Qodalis.Server.Services.DataExplorerPolicyParts.SqlLexer;

namespace Qodalis.Server.Services.DataExplorerPolicyParts;

/// <summary>
/// The tables the tokens name (without CTE names); the lower-case names a row of them goes by (tables, CTEs, aliases);
/// and the indices of the tokens that name or alias them.
/// </summary>
internal sealed class SqlObjectWalk
{
    internal required List<string> Objects { get; init; }

    internal required HashSet<string> RowNames { get; init; }

    internal required HashSet<int> Defined { get; init; }

    internal required bool Undetermined { get; init; }

    /// <summary>A column alias list was written (<c>WITH x(a, b) AS</c>, <c>t AS x(a, b)</c>): columns renamed without naming them.</summary>
    internal required bool AliasLists { get; init; }

    /// <summary>Objects that only a CTE's reference to its own name inside its body (no <c>RECURSIVE</c>) makes a table: see <see cref="SqlObjects.OrUndefined"/>.</summary>
    internal required HashSet<string> Soft { get; init; }

    /// <summary>The indices of the <c>IN</c> tokens that read a table (<c>x IN users</c>, SQLite): a whole table used as a value.</summary>
    internal required List<int> InTables { get; init; }

    /// <summary>The construct the walk cannot follow and therefore reads nothing of (<c>CONTAINSTABLE</c>, an ODBC escape, <c>IN 'name'</c>): the objects are undetermined.</summary>
    internal string? Construct { get; init; }
}

/// <summary>The objects a SQL query names (after FROM, JOIN, INTO, UPDATE, TABLE and the targets of the statements that write, lock, grant on, drop, truncate or rename).</summary>
internal static class SqlObjects
{
    private static readonly HashSet<string> TableWord = new(StringComparer.Ordinal) { "TABLE" };
    private static readonly HashSet<string> CommentTypes = new(StringComparer.Ordinal) { "TABLE", "VIEW", "MATERIALIZED", "FOREIGN" };
    private static readonly HashSet<string> ReindexKinds = new(StringComparer.Ordinal) { "INDEX", "SCHEMA", "DATABASE", "SYSTEM" };
    private static readonly HashSet<string> ShowColumnWords = new(StringComparer.Ordinal) { "COLUMNS", "FIELDS", "INDEX", "INDEXES", "KEYS" };

    /// <summary>
    /// The tables a SQL query names (after FROM, JOIN, INTO, UPDATE, TABLE and the tables the statements that write, lock,
    /// grant on, drop, truncate or rename name), without the CTE names it defines.
    /// </summary>
    internal static List<string> Of(string query, List<SqlToken>[]? tokenSets = null, DataExplorerDialect? dialect = null)
    {
        tokenSets ??= TokenSetsOf(query);
        return OrUndefined(query, tokenSets, dialect) ?? Unchecked(tokenSets);
    }

    internal static List<string> Unchecked(List<SqlToken>[] tokenSets)
    {
        var all = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tokens in tokenSets) foreach (var o in Walk(tokens).Objects) if (seen.Add(o)) all.Add(o);
        return all;
    }

    /// <summary>The tables of <see cref="Of"/>; null when a statement writes something whose table cannot be told (an unknown first word, <c>DROP INDEX name</c> without its table).</summary>
    internal static List<string>? OrUndefined(string query, List<SqlToken>[]? tokenSets = null, DataExplorerDialect? dialect = null)
    {
        tokenSets ??= TokenSetsOf(query);
        var all = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        // A name that a CTE of the text names itself inside its own body (`WITH t AS (... FROM t ...)` without RECURSIVE) is the real table `t` for PostgreSQL
        // and MySQL, and the recursion for SQL Server and SQLite: a source of those two dialects ignores the name where only the other readings see a table
        var ownBody = dialect is DataExplorerDialect.Mssql or DataExplorerDialect.Sqlite;
        foreach (var tokens in tokenSets)
        {
            var walked = Walk(tokens);
            if (walked.Undetermined) return null;
            foreach (var o in walked.Objects) if (!(ownBody && walked.Soft.Contains(o)) && seen.Add(o)) all.Add(o);
        }
        return all;
    }

    /// <summary>The first construct, in any reading, the walk cannot follow (see <see cref="SqlObjectWalk.Construct"/>), as the refusal text; null when there is none.</summary>
    internal static string? Unfollowable(List<SqlToken>[] tokenSets)
    {
        foreach (var tokens in tokenSets)
        {
            var walked = Walk(tokens);
            if (walked.Construct is not null) return $"This source restricts what may be read, and the checks cannot follow {walked.Construct}";
        }
        return null;
    }

    /// <summary>
    /// The dialect whose reading produced these tokens: <c>mssql</c>, <c>postgres</c>, <c>mysql</c>, <c>sqlite</c>; null for the standard reading.
    /// Every reading of a text is walked (a source whose dialect is known included), so a word is judged by the rules of ITS reading.
    /// </summary>
    internal static DataExplorerDialect? ReadingDialect(List<SqlToken> tokens)
    {
        var reading = (tokens as SqlTokenList)?.Reading;
        if (reading is null) return IsTsqlTokens(tokens) ? DataExplorerDialect.Mssql : null;
        if (reading.TsqlLiterals) return DataExplorerDialect.Mssql;
        if (reading.EStrings || reading.DollarQuotes) return DataExplorerDialect.Postgres;
        if (reading.MysqlComments) return DataExplorerDialect.Mysql;
        if (reading.Brackets) return DataExplorerDialect.Sqlite;
        return null;
    }

    private static readonly ConditionalWeakTable<List<SqlToken>, SqlObjectWalk> Walks = new();

    /// <summary><see cref="WalkUncached"/>, once per token list (the checks of one query share the walk).</summary>
    internal static SqlObjectWalk Walk(List<SqlToken> tokens) => Walks.GetValue(tokens, WalkUncached);

    /// <summary><c>Start</c> is where the name begins to stand for the CTE; <c>From</c> where its definition begins (a reference between them is the CTE naming itself).</summary>
    private sealed class Cte(string name, int start, int end, int from)
    {
        public readonly string Name = name;
        public readonly int Start = start;
        public readonly int From = from;
        public int End = end;
    }

    /*
     * THE RULE of this walk, and of every check built on it: on a source that restricts what may be read (AllowedObjects, MaskColumns, DropColumns) every
     * top-level token of the text is accounted for. A construct the walk models is read (a table after FROM, JOIN, INTO, UPDATE, TABLE, USING, REFERENCES, `IN`; the
     * CTE scope; the aliases); a construct it does not model is REFUSED, never skipped: `undetermined` (the objects cannot be told) with, where it can be named, the
     * `construct` ("this source restricts what may be read, and the checks cannot follow <construct>"). A reading judges a word by the rules of its own dialect.
     */
    private static SqlObjectWalk WalkUncached(List<SqlToken> tokens)
    {
        var n = tokens.Count;
        // The tokens of the SQL Server reading are judged with the reserved words of SQL Server only: the other clause words are names there (`FROM t limit, u`)
        var tsql = IsTsqlTokens(tokens);
        var dialect = ReadingDialect(tokens);
        // The words of the clause lists this dialect takes as a bare table alias (`FROM allowed option, secret`); the standard reading takes any of them
        var aliasOk = dialect is DataExplorerDialect.Postgres or DataExplorerDialect.Mysql or DataExplorerDialect.Sqlite ? SqlLists.SqlBareAliasWords[dialect.Value] : tsql ? null : SqlLists.SqlBareAliasWordsAny;
        // The target of a write cannot be told for some statement (an unknown first word, `DROP INDEX name` without its table)
        var undetermined = false;
        string? construct = null;
        void Unfollowable(string what)
        {
            undetermined = true;
            construct ??= what;
        }
        var clauseWords = tsql ? SqlLists.SqlClauseWordsTsql : SqlLists.SqlClauseWords;
        var listEndWords = tsql ? SqlLists.SqlListEndWordsTsql : SqlLists.SqlListEndWords;
        var notATarget = tsql ? SqlLists.SqlNotATargetTsql : SqlLists.SqlNotATarget;
        bool IsName(SqlToken? t) => t is not null && (t.Kind == SqlTokenKind.Ident || t.Kind == SqlTokenKind.Word);
        bool IsPunctAt(int k, string value) => IsPunct(At(tokens, k), value);
        bool IsWordAt(int k, string value) => IsWord(At(tokens, k), value);
        string? WordAt(int k) => At(tokens, k) is { Kind: SqlTokenKind.Word } t ? t.Value : null;
        // A clause word of this dialect that is an alias here: what follows it is a `,`, a `)`, a `;`, the end or a clause (`FROM a option, b`, `FROM a option JOIN b`), never
        // a literal (`LIMIT 5, 10`). `INSERT INTO t VALUES (`, `UPDATE t SET a` and `FOR UPDATE` are no alias.
        bool AliasHere(int k)
        {
            if (At(tokens, k) is not { Kind: SqlTokenKind.Word } t) return false;
            var after = At(tokens, k + 1);
            var follows = after is null || (after.Kind == SqlTokenKind.Punct
                ? !t.LiteralNext && (after.Value == "," || after.Value == ")" || after.Value == ";")
                : after.Kind == SqlTokenKind.Word && SqlLists.SqlTableAliasFollowers.Contains(after.Value));
            return follows && ((aliasOk?.Contains(t.Value) ?? false) || SqlLists.SqlAliasStopWords.Contains(t.Value));
        }
        // A word that ends a FROM or USING list: the shared list-end words (cut down to the reserved ones for SQL Server), and for SQL Server `USING (columns)` of a join, which a table alias with a column list never is there
        bool EndsList(int k) => At(tokens, k) is { Kind: SqlTokenKind.Word } t && ((listEndWords.Contains(t.Value) && !AliasHere(k)) || (tsql && t.Value == "USING" && IsPunctAt(k + 1, "(")));

        // Parenthesis depth of each token (a parenthesis has the depth outside it)
        var depthAt = new int[n];
        var depth = 0;
        for (var k = 0; k < n; k++)
        {
            if (IsPunctAt(k, ")")) depth--;
            depthAt[k] = depth;
            if (IsPunctAt(k, "(")) depth++;
        }
        // The index of the parenthesis closing each `(` (-1: never closed) and of the first `;` from each token on.
        // Looked up instead of scanned for, so a text of many parentheses is read in linear time.
        var matchOf = new int[n];
        Array.Fill(matchOf, -1);
        var unclosed = new Stack<int>();
        for (var k = 0; k < n; k++)
        {
            if (IsPunctAt(k, "(")) unclosed.Push(k);
            else if (IsPunctAt(k, ")") && unclosed.Count > 0) matchOf[unclosed.Pop()] = k;
        }
        var nextSemicolon = new int[n + 1];
        nextSemicolon[n] = int.MaxValue;
        for (var k = n - 1; k >= 0; k--) nextSemicolon[k] = IsPunctAt(k, ";") ? k : nextSemicolon[k + 1];

        var objects = new List<string>();
        var softNames = new HashSet<string>(StringComparer.Ordinal);
        var hardNames = new HashSet<string>(StringComparer.Ordinal);

        // CTE names: WITH [RECURSIVE] name [ (columns) ] AS [[NOT] MATERIALIZED] ( ... ) [, name ...]. Only the names a WITH
        // list defines: `WINDOW w AS (...)`, `CREATE TABLE t AS (...)` and `t AS x(...)` define no table. A CTE stands for a table
        // only until the end of the parentheses (or the statement) it is defined in
        var ctes = new List<Cte>();
        var defined = new HashSet<int>();
        // A column alias list was written: `WITH x(a, b) AS (...)`, `t AS x(a, b)`, `(SELECT ...) AS x(a, b)`
        var aliasLists = false;
        for (var i = 0; i < n; i++)
        {
            if (!IsWordAt(i, "WITH")) continue;
            var j = i + 1;
            var recursive = false;
            if (IsWordAt(j, "RECURSIVE"))
            {
                recursive = true;
                j++;
            }
            for (; ; )
            {
                if (!IsName(At(tokens, j))) break;
                var nameAt = j++;
                var columns = false;
                if (IsPunctAt(j, "("))
                {
                    if (matchOf[j] < 0) break;
                    j = matchOf[j] + 1;
                    columns = true;
                }
                if (!IsWordAt(j, "AS")) break;
                j++;
                if (IsWordAt(j, "NOT")) j++;
                if (IsWordAt(j, "MATERIALIZED")) j++;
                if (!IsPunctAt(j, "(")) break;
                // A CTE stands for itself inside its own body under WITH RECURSIVE, in SQL Server (which has no keyword) and in SQLite (which reads every self-reference as a
                // recursion). In PostgreSQL and MySQL without RECURSIVE its name is in scope only AFTER its body, and inside it still names the real table
                // (`WITH secret AS (SELECT * FROM secret) SELECT * FROM secret` reads the table twice, verified on PostgreSQL 17 and MySQL 8.4).
                // Names match exactly, case included (MySQL's CTE names are case-sensitive: `WITH Secret AS (...) SELECT * FROM secret` reads the table).
                var own = recursive || tsql || dialect == DataExplorerDialect.Sqlite;
                ctes.Add(new Cte(tokens[nameAt].Raw, own || matchOf[j] < 0 ? nameAt : matchOf[j] + 1, n, nameAt));
                defined.Add(nameAt);
                if (columns) aliasLists = true;
                if (matchOf[j] < 0) break;
                j = matchOf[j] + 1;
                if (!IsPunctAt(j, ",")) break;
                j++;
            }
        }
        // A CTE ends at the first `;` or the `)` that closes the parentheses it is in
        var open = new List<Cte>();
        var cteAt = new Dictionary<int, Cte>();
        foreach (var c in ctes) cteAt[c.Start] = c;
        for (var k = 0; k < n; k++)
        {
            var t = tokens[k];
            if (IsPunct(t, ";"))
            {
                foreach (var c in open) c.End = k;
                open.Clear();
            }
            else if (IsPunct(t, ")"))
            {
                while (open.Count > 0 && depthAt[open[^1].From] > depthAt[k])
                {
                    open[^1].End = k;
                    open.RemoveAt(open.Count - 1);
                }
            }
            if (cteAt.TryGetValue(k, out var cte))
            {
                // A definition that ends right where its scope would begin (`(WITH a AS (...))`) has no scope
                if (IsPunct(t, ")") || IsPunct(t, ";")) cte.End = k;
                else open.Add(cte);
            }
        }
        // Per name, the stretches (start, end) it stands for a CTE in, merged and sorted, for a binary search
        var cteRanges = new Dictionary<string, List<(int Start, int End)>>(StringComparer.Ordinal);
        foreach (var c in ctes.OrderBy(x => x.Start))
        {
            if (c.End <= c.Start) continue;
            if (!cteRanges.TryGetValue(c.Name, out var ranges)) cteRanges[c.Name] = ranges = [];
            if (ranges.Count > 0 && c.Start < ranges[^1].End) ranges[^1] = (ranges[^1].Start, Math.Max(ranges[^1].End, c.End));
            else ranges.Add((c.Start, c.End));
        }
        bool IsCte(string name, int at)
        {
            if (!cteRanges.TryGetValue(name, out var ranges)) return false;
            var lo = 0;
            var hi = ranges.Count - 1;
            while (lo < hi)
            {
                var mid = (lo + hi + 1) >> 1;
                if (ranges[mid].Start <= at) lo = mid;
                else hi = mid - 1;
            }
            return ranges[lo].Start <= at && at < ranges[lo].End;
        }
        // A reference to a CTE's own name between its name and the end of its body, where it is no CTE (the real table of PostgreSQL and MySQL): the object is soft
        var ctesByName = new Dictionary<string, List<Cte>>(StringComparer.Ordinal);
        foreach (var c in ctes)
        {
            if (!ctesByName.TryGetValue(c.Name, out var byName)) ctesByName[c.Name] = byName = [];
            byName.Add(c);
        }
        bool InOwnBody(string name, int at) => ctesByName.TryGetValue(name, out var byName) && byName.Any(c => c.From < at && at < c.Start);
        // A table the text reads: counted as an object unless a CTE of this name is in scope there
        void AddObject(string name, int at)
        {
            if (IsCte(name, at)) return;
            objects.Add(name);
            (InOwnBody(name, at) ? softNames : hardNames).Add(name);
        }

        var rowNames = new HashSet<string>(ctes.Select(c => JsText.AsciiLower(c.Name)), StringComparer.Ordinal);
        var inTables = new List<int>();
        var openers = new List<string?>();
        // Where the last FROM or USING list scan stopped, and the depth it ran at: a list that starts inside it,
        // at the same depth, would walk the same tokens again to the same end, so it only reads its first item.
        // This (not any one keyword in SqlListEndWords) is what keeps the walk linear: no token is scanned twice.
        var listEnd = 0;
        var listDepth = -1;
        // The first word of the statement the walk is in
        string? statementFirst = null;
        // Per parenthesis depth, a JOIN was read and its `ON` or `USING (columns)` has not come yet
        var joinPending = new Dictionary<int, bool>();

        // A dotted name; `..` is an empty part (`db..table`, SQL Server's default schema). A SQL Server temporary table is a name
        // too: `#local` (this session only) and `##global` (every session can read it: refused on a source that restricts objects,
        // since no pattern can say whose it is), written as the two or one `#` and the name right behind them.
        (string Name, int Next)? ReadName(int start)
        {
            var first = start;
            var hashes = string.Empty;
            if (IsPunctAt(start, "#"))
            {
                var second = IsPunctAt(start + 1, "#") && tokens[start + 1].Start == tokens[start].End;
                first = start + (second ? 2 : 1);
                hashes = second ? "##" : "#";
                if (!IsName(At(tokens, first)) || tokens[first].Start != tokens[first - 1].End) return null;
                if (second) undetermined = true;
            }
            if (!IsName(At(tokens, first))) return null;
            var parts = new List<string> { hashes + tokens[first].Raw };
            // `[##secret]` is the same global temporary table as `##secret`
            if (parts[0].StartsWith("##", StringComparison.Ordinal)) undetermined = true;
            var k = first + 1;
            // A name has at most a few parts; a longer chain is not read on, so keywords in it cannot make this quadratic
            while (IsPunctAt(k, ".") && parts.Count < SqlLists.MaxNameParts)
            {
                if (IsName(At(tokens, k + 1)))
                {
                    parts.Add(tokens[k + 1].Raw);
                    k += 2;
                }
                else if (IsPunctAt(k + 1, "."))
                {
                    parts.Add(string.Empty);
                    k++;
                }
                else
                {
                    break;
                }
            }
            return (string.Join('.', parts), k);
        }

        // Where a table is named but what stands there is no name the walk can read (`FROM ..t`, `INTO .t`, `FROM @tv`: SQL Server reads a
        // name that starts with dots, and a table variable): the objects cannot be told
        void UnreadableTarget(int k)
        {
            var u = At(tokens, k);
            if (u is { Kind: SqlTokenKind.Punct } && (u.Value == "." || u.Value == "@")) undetermined = true;
        }

        // An alias `[AS] alias` at `k` (a table's, or a derived table's, whose row it names), and a column alias list after it
        // (`AS x(a, b)`: it renames columns, so a mask by column name cannot see which column is which). Returns the index after.
        int ReadAlias(int k)
        {
            var named = false;
            if (IsWordAt(k, "AS"))
            {
                if (IsName(At(tokens, k + 1)))
                {
                    rowNames.Add(JsText.AsciiLower(tokens[k + 1].Raw));
                    defined.Add(k + 1);
                    named = true;
                }
                k += 2;
            }
            else if (At(tokens, k) is { Kind: SqlTokenKind.Word } w && (AliasHere(k) || (!clauseWords.Contains(w.Value)
                && !EndsList(k) && !SqlLists.SqlAliasStopWords.Contains(w.Value))))
            {
                rowNames.Add(JsText.AsciiLower(w.Raw));
                defined.Add(k);
                k++;
                named = true;
            }
            if (named && IsPunctAt(k, "(")) aliasLists = true;
            return k;
        }

        string LastPart(string name) => name[(name.LastIndexOf('.') + 1)..];

        // A table (with its alias) at `k`; in a FROM or USING list `f(...)` is a function, not a table.
        // Returns the index after it.
        int ReadTable(int k, bool inList)
        {
            if (WordAt(k) is "ONLY" or "LATERAL") k++;
            // A reserved clause word is no table name (`FROM WHERE`, `SELECT apply FROM t`): a table with such a name is written quoted, and where one stands the
            // text is read by no database that way: refused. A clause word this dialect does not reserve IS a name here (`FROM option`).
            if (WordAt(k) is { } word && (clauseWords.Contains(word) || listEndWords.Contains(word)))
            {
                var bare = aliasOk?.Contains(word) ?? false;
                if (bare && !IsPunctAt(k + 1, "("))
                {
                    // read below as the table it names
                }
                else if (!(bare || tsql))
                {
                    Unfollowable($"the clause word {JsText.AsciiUpper(tokens[k].Raw)} where a table name stands (write a table of that name quoted)");
                    return k;
                }
                else
                {
                    return k;
                }
            }
            var name = ReadName(k);
            if (name is null) UnreadableTarget(k);
            if (name is not null && inList && IsPunctAt(name.Value.Next, "(") && SqlLists.SqlTableReferencingFunctions.Contains(JsText.AsciiLower(LastPart(name.Value.Name))))
            {
                Unfollowable(JsText.AsciiUpper(LastPart(name.Value.Name)));
            }
            if (name is null || (inList && IsPunctAt(name.Value.Next, "("))) return k;
            AddObject(name.Value.Name, k);
            rowNames.Add(JsText.AsciiLower(LastPart(name.Value.Name)));
            for (var d = k; d < name.Value.Next; d++) defined.Add(d);
            return ReadAlias(name.Value.Next);
        }

        // An item of a FROM, USING or JOIN list at `k`: a table, a function, a subquery (read by the walk; its alias names a row)
        // or a parenthesised table list (`(a, b)`, `(a)`, `((a JOIN b ON ...))`), whose tables are read like the ones outside.
        // Returns the index after it. A list nested deeper than MaxTableListLevels or one that holds nothing readable cannot be
        // told, so the walk says so (`undetermined`) and the object check refuses the query.
        int ReadItem(int k, bool inList, int level)
        {
            if (WordAt(k) is "ONLY" or "LATERAL") k++;
            // `{ OJ a LEFT OUTER JOIN b ON ... }` (ODBC escape): a shape this walk does not read
            if (IsPunctAt(k, "{"))
            {
                Unfollowable("an ODBC escape (`{ OJ ... }`)");
                return k;
            }
            if (!IsPunctAt(k, "(")) return ReadTable(k, inList);
            var close = matchOf[k];
            // Never closed, or a `;` inside: the list ends there (the scan that calls this stops at it), and what the parenthesis held was not read
            if (close < 0 || nextSemicolon[k] < close)
            {
                Unfollowable("an unclosed parenthesis in a table list");
                return k;
            }
            if (level >= SqlLists.MaxTableListLevels)
            {
                undetermined = true;
                return close + 1;
            }
            var inner = k + 1;
            while (IsPunctAt(inner, "(")) inner++;
            var first = At(tokens, inner);
            if (first is { Kind: SqlTokenKind.Word } && SqlLists.SqlSubqueryStarts.Contains(first.Value)) return ReadAlias(close + 1);
            if (first is null || (first.Kind == SqlTokenKind.Punct && (first.Value == ")" || first.Value == "," || first.Value == ";")))
            {
                undetermined = true;
                return close + 1;
            }
            // A table list: every item between the parentheses, separated by commas at this level
            var m = k + 1;
            for (; ; )
            {
                m = ReadItem(m, true, level + 1);
                var comma = -1;
                for (; m < close; m++)
                {
                    if (IsPunctAt(m, "("))
                    {
                        if (matchOf[m] < 0) break;
                        m = matchOf[m];
                    }
                    else if (IsPunctAt(m, ","))
                    {
                        comma = m;
                        break;
                    }
                }
                if (comma < 0) break;
                m = comma + 1;
            }
            return ReadAlias(close + 1);
        }

        int SkipWords(int k, HashSet<string> words)
        {
            for (var step = 0; step < 8; step++)
            {
                var w = WordAt(k);
                if (w is null || !words.Contains(w)) break;
                k++;
            }
            return k;
        }

        // The index after the parentheses opening at `k` (`TOP (10)`, `VACUUM (FULL)`); `k` when none open there
        int SkipParens(int k) => IsPunctAt(k, "(") && matchOf[k] >= 0 ? matchOf[k] + 1 : k;

        // A table that a statement writes, locks, grants on or drops: counted as an object like one it reads. -1 when none stands at `k`.
        int AddTarget(int k)
        {
            var word = WordAt(k);
            if (word is not null && (notATarget.Contains(word) || SqlLists.SqlStatementVerbs.Contains(word)
                || clauseWords.Contains(word) || listEndWords.Contains(word))) return -1;
            var name = ReadName(k);
            if (name is null)
            {
                UnreadableTarget(k);
                return -1;
            }
            AddObject(name.Value.Name, k);
            rowNames.Add(JsText.AsciiLower(LastPart(name.Value.Name)));
            for (var d = k; d < name.Value.Next; d++) defined.Add(d);
            return name.Value.Next;
        }

        // `a, b, c` (TRUNCATE, DROP TABLE, LOCK): every name; the words after one (`RESTART IDENTITY`, `READ`) are skipped up to the comma
        bool AddTargets(int k)
        {
            var any = false;
            for (var step = 0; step < 64; step++)
            {
                var next = AddTarget(SkipWords(k, SqlLists.SqlTargetModifiers));
                if (next < 0) break;
                any = true;
                k = next;
                for (var m = 0; m < 3 && At(tokens, k) is { Kind: SqlTokenKind.Word } w && !clauseWords.Contains(w.Value) && !EndsList(k); m++) k++;
                if (!IsPunctAt(k, ",")) break;
                k++;
            }
            return any;
        }

        // Whether `DELETE` is followed by a list of names and then `FROM` (`DELETE t1, t2 FROM t1 JOIN t2 ON ...`)
        bool DeleteNamesFrom(int k)
        {
            for (var step = 0; step < 16; step++)
            {
                var name = IsWordAt(k, "FROM") ? null : ReadName(k);
                if (name is null) return false;
                k = name.Value.Next;
                if (IsWordAt(k, "FROM")) return true;
                if (!IsPunctAt(k, ",")) return false;
                k++;
            }
            return false;
        }

        // The tables a statement writes, from the word that starts it (or, for the data statements, anywhere: SQL Server runs a
        // second statement without a `;`)
        void WriteTargets(int i, bool start)
        {
            var value = tokens[i].Value;
            var prev = At(tokens, i - 1);
            // A write whose target cannot be read is refused where it starts a statement, and in a text SQL Server runs (it runs a statement after another with no `;`) anywhere
            void Found(bool ok)
            {
                if (!ok && (start || tsql)) undetermined = true;
            }
            switch (value)
            {
                case "DELETE":
                case "INSERT":
                case "REPLACE":
                case "MERGE":
                case "TRUNCATE":
                    {
                        // `REPLACE(a, b, c)`; `ON DELETE CASCADE`; `BEFORE INSERT ON t`; `CREATE OR REPLACE VIEW` (an `INSERT OR REPLACE` names its table at the INSERT)
                        if (IsPunctAt(i + 1, "(") || (prev is { Kind: SqlTokenKind.Word } && SqlLists.SqlActionBefore.Contains(prev.Value))) return;
                        // `GRANT SELECT, INSERT ON t TO x`: the privileges, no statement
                        if (statementFirst is "GRANT" or "REVOKE" or "DENY") return;
                        if (value == "REPLACE" && WordAt(i - 1) == "OR") return;
                        // MySQL and SQL Server `DELETE t1[, t2] FROM t1 JOIN t2 ...`: the names before FROM are tables or aliases of the FROM list, read there
                        if (value == "DELETE" && DeleteNamesFrom(i + 1)) return;
                        var k = SkipWords(i + 1, SqlLists.SqlTargetModifiers);
                        if (WordAt(k) == "TOP") k = SkipWords(SkipParens(k + 1), SqlLists.SqlTargetModifiers);
                        Found(value == "TRUNCATE" ? AddTargets(k) : AddTarget(k) >= 0);
                        return;
                    }
                case "UPDATE":
                    {
                        if (prev is { Kind: SqlTokenKind.Word } && SqlLists.SqlActionBefore.Contains(prev.Value)) return;
                        if (IsPunctAt(i + 1, "(")) return;
                        // MySQL's `UPDATE a, b SET ...` writes both; SQL Server's `UPDATE TOP (n) t SET ...`
                        var k = SkipWords(i + 1, SqlLists.SqlTargetModifiers);
                        if (WordAt(k) == "TOP") k = SkipWords(SkipParens(k + 1), SqlLists.SqlTargetModifiers);
                        Found(AddTargets(k));
                        return;
                    }
                case "PARTITION":
                    // ALTER TABLE a ATTACH PARTITION secret FOR VALUES ...
                    if (WordAt(i - 1) == "ATTACH" || WordAt(i - 1) == "DETACH") AddTarget(i + 1);
                    return;
                case "COPY":
                    if (start && !IsPunctAt(i + 1, "(")) Found(AddTarget(i + 1) >= 0);
                    return;
                case "LOCK":
                    if (start) Found(AddTargets(SkipWords(i + 1, SqlLists.SqlTargetModifiers)));
                    return;
                case "HANDLER":
                    if (start) Found(AddTarget(i + 1) >= 0);
                    return;
                case "VACUUM":
                case "ANALYZE":
                case "CLUSTER":
                case "REINDEX":
                    {
                        if (!start) return;
                        var k = i + 1;
                        for (var step = 0; step < 6; step++)
                        {
                            var next = SkipWords(SkipParens(k), SqlLists.SqlMaintenanceOptions);
                            if (next == k) break;
                            k = next;
                        }
                        if (value == "REINDEX" && ReindexKinds.Contains(WordAt(k) ?? string.Empty))
                        {
                            undetermined = true;
                            return;
                        }
                        Found(AddTarget(k) >= 0);
                        return;
                    }
                case "GRANT":
                case "REVOKE":
                case "DENY":
                    {
                        if (!start && !SqlLists.SqlPrivilegeWords.Contains(WordAt(i + 1) ?? string.Empty)) return;
                        var on = -1;
                        for (int k = i + 1, step = 0; k < n && step < 64 && !IsPunctAt(k, ";"); k++, step++)
                        {
                            if (WordAt(k) == "ON")
                            {
                                on = k;
                                break;
                            }
                        }
                        var at = on < 0 ? -1 : SkipWords(on + 1, TableWord);
                        if (at < 0 || SqlLists.SqlGrantNotTable.Contains(WordAt(at) ?? string.Empty) || IsPunctAt(at, ":"))
                        {
                            undetermined = true;
                            return;
                        }
                        if (!AddTargets(at)) undetermined = true;
                        return;
                    }
                case "RENAME":
                    {
                        // ALTER TABLE a RENAME TO b; RENAME TABLE a TO b, c TO d
                        if (WordAt(i + 1) == "TO" || WordAt(i + 1) == "AS")
                        {
                            AddTarget(i + 2);
                            return;
                        }
                        if (!start) return;
                        var k = SkipWords(i + 1, TableWord);
                        var any = false;
                        for (var step = 0; step < 64; step++)
                        {
                            var a = AddTarget(k);
                            if (a < 0 || WordAt(a) != "TO") break;
                            any = true;
                            var b = AddTarget(a + 1);
                            if (b < 0) break;
                            k = b;
                            if (!IsPunctAt(k, ",")) break;
                            k++;
                        }
                        Found(any);
                        return;
                    }
                case "COMMENT":
                    {
                        if (!start) return;
                        var type = WordAt(i + 2);
                        if (WordAt(i + 1) != "ON")
                        {
                            Found(false);
                            return;
                        }
                        if (type == "COLUMN")
                        {
                            var name = ReadName(i + 3);
                            var parts = name is not null ? name.Value.Name.Split('.') : [];
                            if (parts.Length < 2)
                            {
                                Found(false);
                                return;
                            }
                            objects.Add(string.Join('.', parts[..^1]));
                            return;
                        }
                        Found(CommentTypes.Contains(type ?? string.Empty) && AddTarget(SkipWords(i + 2, CommentTypes)) >= 0);
                        return;
                    }
                case "DROP":
                case "ALTER":
                case "CREATE":
                    {
                        // `SHOW CREATE TABLE t` reads the table t; the other objects it shows (`PROCEDURE`, `EVENT`, ...) are not told
                        if (value == "CREATE" && WordAt(i - 1) == "SHOW")
                        {
                            if (WordAt(i + 1) == "TABLE" || WordAt(i + 1) == "VIEW") AddTarget(i + 2);
                            else undetermined = true;
                            return;
                        }
                        // The first kind of object named within a few words: `CREATE OR REPLACE VIEW`, `CREATE UNIQUE INDEX`, `DROP TABLE IF EXISTS`
                        string? type = null;
                        var at = -1;
                        for (int k = i + 1, step = 0; k < n && step < 12; k++, step++)
                        {
                            if (IsPunctAt(k, ";") || IsPunctAt(k, "(")) break;
                            var w = WordAt(k);
                            if (w is not null && SqlLists.SqlDdlTypes.Contains(w))
                            {
                                type = w;
                                at = k;
                                break;
                            }
                        }
                        if (type == "TABLE" || type == "VIEW")
                        {
                            Found(value == "DROP" ? AddTargets(at + 1) : AddTarget(SkipWords(at + 1, SqlLists.SqlTargetModifiers)) >= 0);
                        }
                        else if (type == "INDEX")
                        {
                            var on = -1;
                            for (int k = at + 1, step = 0; k < n && step < 24 && !IsPunctAt(k, ";"); k++, step++)
                            {
                                if (WordAt(k) == "ON")
                                {
                                    on = k;
                                    break;
                                }
                            }
                            Found(on >= 0 && AddTarget(SkipWords(on + 1, SqlLists.SqlTargetModifiers)) >= 0);
                        }
                        else
                        {
                            Found(false);
                        }
                        return;
                    }
            }
        }

        for (var i = 0; i < n; i++)
        {
            var t = tokens[i];
            if (IsPunct(t, "("))
            {
                openers.Add(i > 0 && tokens[i - 1].Kind == SqlTokenKind.Word ? tokens[i - 1].Value : null);
                joinPending[depthAt[i] + 1] = false;
                continue;
            }
            if (IsPunct(t, ";"))
            {
                joinPending.Clear();
                continue;
            }
            if (IsPunct(t, ")"))
            {
                if (openers.Count > 0) openers.RemoveAt(openers.Count - 1);
                continue;
            }
            // A function that takes a TABLE as its argument (SQL Server `CONTAINSTABLE(secret, ...)`): the walk does not read its argument as a table
            if (IsName(t) && IsPunctAt(i + 1, "(") && !IsPunctAt(i - 1, ".") && SqlLists.SqlTableReferencingFunctions.Contains(JsText.AsciiLower(t.Raw))) Unfollowable(JsText.AsciiUpper(t.Raw));
            if (t.Kind != SqlTokenKind.Word) continue;
            var statementStart = i == 0 || IsPunctAt(i - 1, ";");
            if (statementStart) statementFirst = t.Value;
            if (statementStart && !SqlLists.SqlKnownStatementWords.Contains(t.Value)) undetermined = true;
            WriteTargets(i, statementStart);
            // `TRUNCATE a CASCADE`, `DROP TABLE a CASCADE` reach the tables that depend on a: no pattern can tell which
            if (t.Value == "CASCADE" && SqlLists.SqlCascadeStatements.Contains(statementFirst ?? string.Empty)
                && !(i > 0 && tokens[i - 1].Kind == SqlTokenKind.Word && SqlLists.SqlActionBeforeCascade.Contains(tokens[i - 1].Value)))
            {
                undetermined = true;
            }
            if (statementStart && (t.Value == "DESCRIBE" || t.Value == "DESC" || t.Value == "EXPLAIN"))
            {
                var next = At(tokens, i + 1);
                if (IsName(next) && !(next!.Kind == SqlTokenKind.Word && SqlLists.SqlExplainWords.Contains(next.Value))) ReadTable(i + 1, false);
                continue;
            }
            if (t.Value == "FROM" || t.Value == "USING")
            {
                if (t.Value == "FROM" && SqlLists.SqlFromFunctions.Contains(openers.Count > 0 ? openers[^1] ?? string.Empty : string.Empty)) continue;
                // REVOKE ... FROM <grantee>: a role, no table
                if (t.Value == "FROM" && (statementFirst == "REVOKE" || statementFirst == "DENY")) continue;
                // SQLite reads `FROM 'secret'` as the table secret, and a string is no token of this walk: no table can be told
                if (t.StringNext && t.Value == "FROM") undetermined = true;
                // `JOIN b USING (id)`: the columns of a join, no table list (a USING without a JOIN before it, `DELETE ... USING a, b` or
                // `MERGE ... USING s`, names tables)
                if (t.Value == "USING" && joinPending.GetValueOrDefault(depthAt[i]))
                {
                    joinPending[depthAt[i]] = false;
                    continue;
                }
                // Every item of the list: a table, a subquery or a function, up to the next `,` at this depth
                var k = i + 1;
                if (i < listEnd && depthAt[i] == listDepth)
                {
                    ReadItem(k, true, 0);
                    continue;
                }
                for (; ; )
                {
                    k = ReadItem(k, true, 0);
                    var next = -1;
                    for (; k < n; k++)
                    {
                        var u = tokens[k];
                        if (IsPunct(u, "("))
                        {
                            // Skip the parentheses; a `;` inside them (or no closing one) ends the list
                            if (matchOf[k] < 0 || nextSemicolon[k] < matchOf[k]) break;
                            k = matchOf[k];
                        }
                        else if (IsPunct(u, ")") || IsPunct(u, ";"))
                        {
                            break;
                        }
                        else if (IsPunct(u, ","))
                        {
                            if (u.StringNext) undetermined = true;
                            next = k + 1;
                            break;
                        }
                        else if (EndsList(k))
                        {
                            // SQL Server: `FROM t FOR SYSTEM_TIME ALL, secret` goes on after the temporal clause
                            if (u.Value == "FOR" && IsWordAt(k + 1, "SYSTEM_TIME")) continue;
                            // A clause word straight before a `,` (no literal: `LIMIT 5, 10`) is an alias this reading reserves but another version or dialect may not
                            // (`FROM a option, secret`): the list goes on, so no table after it is missed
                            if (IsPunctAt(k + 1, ",") && !u.LiteralNext) continue;
                            break;
                        }
                    }
                    if (next < 0) break;
                    k = next;
                }
                listEnd = k;
                listDepth = depthAt[i];
                continue;
            }
            // `x IN users`, `x NOT IN main."users"` (SQLite): `IN` followed by a name that is no list reads that TABLE. A string (`IN 'users'`) is read as a table name
            // too and cannot be told here. Other databases have no such form; the words that follow `IN` there (`IN BOOLEAN MODE`, `IN SHARE MODE`) are no table.
            if (t.Value == "IN" && statementFirst != "SHOW" && !IsPunctAt(i - 1, "."))
            {
                var inNext = At(tokens, i + 1);
                if (t.StringNext)
                {
                    Unfollowable("`IN` followed by a string (SQLite reads it as a table name)");
                }
                else if (IsName(inNext) && !(inNext!.Kind == SqlTokenKind.Word && SqlLists.SqlInNotATable.Contains(inNext.Value)) && !IsPunctAt(i + 2, "("))
                {
                    if (AddTarget(i + 1) >= 0) inTables.Add(i);
                }
                continue;
            }
            // `SHOW COLUMNS IN users` names a table as `FROM` does
            if (t.Value == "IN" && statementFirst == "SHOW" && ShowColumnWords.Contains(WordAt(i - 1) ?? string.Empty))
            {
                ReadTable(i + 1, false);
                continue;
            }
            // UPDATE is read by WriteTargets (its modifiers, `FOR UPDATE`); `DROP TABLE IF EXISTS x` names x
            if (t.Value == "UPDATE") continue;
            // A foreign key reads the table it references to check its rows
            if (t.Value == "REFERENCES")
            {
                ReadTable(i + 1, false);
                continue;
            }
            if (t.Value == "ON" && joinPending.GetValueOrDefault(depthAt[i]))
            {
                joinPending[depthAt[i]] = false;
                continue;
            }
            // `SELECT STRAIGHT_JOIN a`, `SELECT apply FROM t`: a select modifier and a column, no join
            if (t.Value == "STRAIGHT_JOIN" && SqlLists.SqlSelectModifiers.Contains(WordAt(i - 1) ?? string.Empty)) continue;
            if (t.Value == "APPLY" && !(WordAt(i - 1) == "CROSS" || WordAt(i - 1) == "OUTER")) continue;
            if (t.Value == "JOIN" || t.Value == "STRAIGHT_JOIN") joinPending[depthAt[i]] = true;
            if (t.Value == "JOIN" || t.Value == "STRAIGHT_JOIN" || t.Value == "APPLY")
            {
                if (t.StringNext) undetermined = true;
                ReadItem(i + 1, true, 0);
                continue;
            }
            // SHOW TABLE STATUS: `TABLE` there is no table keyword
            if (t.Value == "TABLE" && statementFirst == "SHOW") continue;
            if (SqlLists.SqlObjectKeywords.Contains(t.Value)) ReadTable(t.Value == "TABLE" ? SkipWords(i + 1, SqlLists.SqlTargetModifiers) : i + 1, false);
        }
        return new SqlObjectWalk
        {
            Objects = objects.Distinct(StringComparer.Ordinal).ToList(),
            RowNames = rowNames,
            Defined = defined,
            Undetermined = undetermined,
            AliasLists = aliasLists,
            Soft = softNames.Where(name => !hardNames.Contains(name)).ToHashSet(StringComparer.Ordinal),
            InTables = inTables,
            Construct = construct,
        };
    }
}
