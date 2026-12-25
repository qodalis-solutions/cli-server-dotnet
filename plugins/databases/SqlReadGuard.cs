using System.Text;
using System.Text.RegularExpressions;

namespace Qodalis.Cli.Plugin.Databases;

/// <summary>
/// The read-only check of <c>databases.query</c> (contract section 22.3): the statement is read with the quoting rules of its dialect and refused when it is not one plain
/// SELECT-like statement, or cannot be read with certainty. It is a guard behind which sit the database's own read-only transaction (PostgreSQL, MySQL) or <c>PRAGMA query_only</c>
/// (SQLite), and on PostgreSQL the statement is also sent so the server accepts exactly one (<see cref="CliSqlSession.QuerySingleStatementAsync"/>).
/// </summary>
public static partial class SqlReadGuard
{
    public const string Uncertain = "the statement cannot be read with certainty (an unterminated quote or comment, or quoting that depends on the server settings); write it plainly or use parameters";

    [GeneratedRegex(@"^(select|with|show|describe|explain|values)\b", RegexOptions.IgnoreCase | RegexOptions.ECMAScript)]
    private static partial Regex ReadStart();

    [GeneratedRegex(@"\b(insert|update|delete|merge|drop|alter|create|truncate|grant|revoke|exec|execute|call|attach|detach|replace|vacuum|copy|lock|set|into)\b", RegexOptions.IgnoreCase | RegexOptions.ECMAScript)]
    private static partial Regex WriteWords();

    /// <summary>SQL Server has no read-only mode: these reach out of the database or run procedures.</summary>
    [GeneratedRegex(@"\b(openquery|openrowset|opendatasource)\b|\b(xp|sp)_\w+", RegexOptions.IgnoreCase | RegexOptions.ECMAScript)]
    private static partial Regex MssqlReach();

    private const string Generic = "generic";

    private static bool IdentChar(char c) => char.IsAsciiLetterOrDigit(c) || c is '_' or '$' || c >= '\u0080';
    private static bool TagStart(char c) => char.IsAsciiLetter(c) || c == '_' || c >= '\u0080';
    private static bool TagChar(char c) => char.IsAsciiLetterOrDigit(c) || c == '_' || c >= '\u0080';

    /// <summary>
    /// The statement without comments and quoted text (their contents cannot hide a keyword or a second statement), read with the quoting rules of the dialect: PostgreSQL
    /// dollar-quoted strings, <c>E'...'</c> strings with backslash escapes and nested block comments; MySQL <c>#</c> comments, <c>--</c> comments only before a space, executable
    /// comments (refused); <c>[...]</c> as a quoted name only on SQL Server and SQLite (on PostgreSQL it is an array index). Null when the text cannot be read with certainty: an
    /// unterminated quote or comment, a MySQL string with a backslash (its meaning depends on the server's sql_mode).
    /// </summary>
    public static string? Bare(string sql, string dialect = Generic)
    {
        var pg = dialect == CliSqlDialects.Postgres;
        var my = dialect == CliSqlDialects.MySql;
        var generic = dialect == Generic;
        var brackets = dialect is CliSqlDialects.SqlServer or CliSqlDialects.Sqlite || generic;
        var nested = pg || dialect == CliSqlDialects.SqlServer || generic;
        var output = new StringBuilder();
        var i = 0;
        var n = sql.Length;

        // The index after the closing quote of a quoted run; -1 when unterminated. `backslash`: a backslash escapes the next character.
        int Quoted(int from, char close, bool backslash)
        {
            var j = from;
            while (j < n)
            {
                if (backslash && sql[j] == '\\') { j += 2; continue; }
                if (sql[j] == close)
                {
                    if (j + 1 < n && sql[j + 1] == close) { j += 2; continue; }
                    return j + 1;
                }
                j++;
            }
            return -1;
        }
        char At(int index) => index >= 0 && index < n ? sql[index] : '\0';
        char Last(int back) => output.Length >= back ? output[^back] : ' ';

        while (i < n)
        {
            var c = sql[i];
            var next = At(i + 1);
            if (c == '-' && next == '-' && (!my || i + 2 >= n || char.IsWhiteSpace(sql[i + 2]) || sql[i + 2] < ' '))
            {
                while (i < n && sql[i] != '\n') i++;
                output.Append(' ');
            }
            else if (my && c == '#')
            {
                while (i < n && sql[i] != '\n') i++;
                output.Append(' ');
            }
            else if (c == '/' && next == '*')
            {
                if (my && (At(i + 2) is '!' or '+')) return null;
                var depth = 1;
                var j = i + 2;
                while (j < n && depth > 0)
                {
                    if (sql[j] == '*' && At(j + 1) == '/') { depth--; j += 2; }
                    else if (nested && sql[j] == '/' && At(j + 1) == '*') { depth++; j += 2; }
                    else j++;
                }
                if (depth > 0) return null;
                i = j;
                output.Append(' ');
            }
            else if (c == '\'')
            {
                var escape = pg && Last(1) is 'E' or 'e' && !IdentChar(Last(2));
                // MySQL reads a backslash as an escape unless sql_mode says otherwise: a string with one is not read with certainty
                var end = Quoted(i + 1, '\'', escape || my);
                if (end < 0 || (my && sql.AsSpan(i, end - i).Contains('\\'))) return null;
                if (escape) output.Length--;
                i = end;
                output.Append("''");
            }
            else if (c == '"')
            {
                var end = Quoted(i + 1, '"', false);
                if (end < 0 || (my && sql.AsSpan(i, end - i).Contains('\\'))) return null;
                i = end;
                output.Append("''");
            }
            else if (c == '`')
            {
                var end = Quoted(i + 1, '`', false);
                if (end < 0) return null;
                i = end;
                output.Append("''");
            }
            else if (c == '[' && brackets)
            {
                var end = Quoted(i + 1, ']', false);
                if (end < 0) return null;
                i = end;
                output.Append("''");
            }
            else if (c == '$' && (pg || generic) && !IdentChar(Last(1)))
            {
                // `$$` or `$tag$` opens a string that ends at the same marker; `$1` is a parameter
                var j = i + 1;
                if (j < n && TagStart(sql[j])) while (j < n && TagChar(sql[j])) j++;
                if (At(j) == '$' && j < n)
                {
                    var marker = sql.Substring(i, j + 1 - i);
                    var close = sql.IndexOf(marker, j + 1, StringComparison.Ordinal);
                    if (close < 0) return null;
                    i = close + marker.Length;
                    output.Append("''");
                }
                else
                {
                    output.Append(c);
                    i++;
                }
            }
            else
            {
                output.Append(c);
                i++;
            }
        }
        return output.ToString();
    }

    private static string TrimEnd(string scanned) => Regex.Replace(scanned.Trim(), @";\s*$", "");

    /// <summary>Why a statement is not a plain read, or null: one SELECT-like statement only, no writing keyword, nothing the scanner cannot read with certainty.</summary>
    public static string? NotReadOnly(string sql, string dialect = Generic)
    {
        var scanned = Bare(sql, dialect);
        if (scanned == null) return Uncertain;
        var text = TrimEnd(scanned);
        if (text == "") return "the statement is empty";
        if (text.Contains(';')) return "only one statement is allowed";
        if (!ReadStart().IsMatch(text)) return "a read-only query starts with SELECT, WITH, SHOW, DESCRIBE, EXPLAIN or VALUES (set write: true for anything else)";
        // SET and INTO are the only words a read can contain by accident; they are refused all the same (SELECT ... INTO writes)
        var word = WriteWords().Match(text);
        if (word.Success) return $"{word.Groups[1].Value.ToUpperInvariant()} is not allowed in a read-only query (set write: true)";
        if ((dialect is CliSqlDialects.SqlServer or Generic) && MssqlReach().IsMatch(text)) return "OPENQUERY, OPENROWSET, OPENDATASOURCE and xp_ / sp_ procedures are not allowed in a read-only query";
        return null;
    }

    /// <summary>Why the text is not exactly one statement (a <c>;</c> outside quotes and comments, or text that cannot be read with certainty).</summary>
    public static string? NotOneStatement(string sql, string dialect = Generic)
    {
        var scanned = Bare(sql, dialect);
        if (scanned == null) return Uncertain;
        var text = TrimEnd(scanned);
        if (text == "") return "the statement is empty";
        return text.Contains(';') ? "only one statement is allowed" : null;
    }
}
