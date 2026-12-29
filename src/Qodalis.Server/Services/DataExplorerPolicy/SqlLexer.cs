using System.Globalization;
using System.Text;
using Qodalis.Server.Abstractions.DataExplorer;

namespace Qodalis.Server.Services.DataExplorerPolicyParts;

internal enum SqlTokenKind { Word, Ident, Punct, Literal }

/// <summary>A SQL token. Words keep their text upper-cased in <see cref="Value"/> and as written in <see cref="Raw"/>.</summary>
internal sealed class SqlToken(SqlTokenKind kind, string value, string raw, int start, int end)
{
    internal SqlTokenKind Kind { get; } = kind;

    /// <summary>Upper-case for words, as written for quoted identifiers.</summary>
    internal string Value { get; } = value;

    /// <summary>As written (words keep their case for object names).</summary>
    internal string Raw { get; } = raw;

    /// <summary>Where the token starts in the query.</summary>
    internal int Start { get; } = start;

    /// <summary>The index after the token in the query.</summary>
    internal int End { get; } = end;

    /// <summary>A string literal follows this token, with only blanks and comments between them (set by the tokenizer, so no check scans ahead for it).</summary>
    internal bool StringNext { get; set; }

    /// <summary>A number or a string literal follows this token, with only blanks and comments between them: it is no alias or name that ends a list (<c>KILL 53</c>).</summary>
    internal bool LiteralNext { get; set; }

    /// <summary>A number or a string literal comes before this token, with only blanks and comments between them: a complete operand stands before it, so a word here is no column name that follows an operator.</summary>
    internal bool LiteralBefore { get; set; }

    /// <summary>The token was read the way SQL Server reads (<see cref="SqlReading.TsqlLiterals"/>): the one reading whose tokens a T-SQL rule may judge.</summary>
    internal bool Tsql { get; set; }

    /// <summary>An identifier that was written with double quotes under a reading where they are a string (MySQL without <c>ANSI_QUOTES</c>): a name where a name stands, a string where a value stands.</summary>
    internal bool Dq { get; set; }
}

/// <summary>A character the policy cannot classify with certainty: where it is (UTF-16 index), and its code point (see <see cref="SqlLexer.UnclassifiedCharacter"/>).</summary>
internal readonly record struct UnclassifiedCharacter(int Index, int CodePoint);

/// <summary>
/// The tokens of a text; <see cref="Unclassified"/> is the first character outside strings, quoted names and comments that no database reads the
/// same way, <see cref="Reading"/> the reading the text was read under.
/// </summary>
internal sealed class SqlTokenList : List<SqlToken>
{
    internal UnclassifiedCharacter? Unclassified { get; set; }

    internal SqlReading? Reading { get; set; }
}

/// <summary>
/// How a dialect reads quotes and comments. The data explorer does not know which database a <c>sql</c> source is, so a
/// query is checked under the reading of each dialect (<see cref="SqlLexer.Readings"/>): a quote or comment one
/// dialect skips cannot hide a statement another one runs. Compared by reference: the standard reading is one instance.
/// </summary>
internal sealed class SqlReading
{
    /// <summary><c>\'</c> escapes a quote in strings (MySQL; Postgres without <c>standard_conforming_strings</c>).</summary>
    internal bool BackslashEscapes { get; init; }

    /// <summary><c>"..."</c> is a string, not an identifier (MySQL without <c>ANSI_QUOTES</c>).</summary>
    internal bool DoubleQuotedStrings { get; init; }

    /// <summary><c>E'...'</c> strings take backslash escapes (Postgres).</summary>
    internal bool EStrings { get; init; }

    /// <summary><c>$tag$ ... $tag$</c> strings (Postgres).</summary>
    internal bool DollarQuotes { get; init; }

    /// <summary>Block comments nest (Postgres, SQL Server).</summary>
    internal bool NestedComments { get; init; }

    /// <summary><c>#</c> starts a comment, <c>--</c> only before a space, a control character or the end (never before a non-ASCII space), a name may start with digits (<c>9logs</c>), and the text of <c>/*! ... */</c> runs (MySQL).</summary>
    internal bool MysqlComments { get; init; }

    /// <summary><c>[name]</c> is a quoted identifier (SQL Server, SQLite).</summary>
    internal bool Brackets { get; init; }

    /// <summary>A character from U+0080 up starts a name only when it is a letter (SQL Server).</summary>
    internal bool UnicodeLettersOnly { get; init; }

    /// <summary>
    /// T-SQL literals (SQL Server): the exponent digits of a float are optional (<c>1e</c>, <c>1e+</c> and <c>1.5e-</c> are complete numbers, so
    /// <c>1eSELECT 2</c> is two statements), and every currency symbol is a money prefix (<c>£5</c>, <c>€.5</c>, <c>$5</c>).
    /// </summary>
    internal bool TsqlLiterals { get; init; }
}

/// <summary>SQL tokens: words, quoted identifiers and punctuation, read under each dialect's quoting and comment rules.</summary>
internal static class SqlLexer
{
    /// <summary>MySQL (with and without <c>ANSI_QUOTES</c> and <c>NO_BACKSLASH_ESCAPES</c>), Postgres (with and without <c>standard_conforming_strings</c>), SQL Server and SQLite.</summary>
    internal static readonly SqlReading[] Readings =
    [
        new() { BackslashEscapes = true, DoubleQuotedStrings = true, MysqlComments = true },
        new() { BackslashEscapes = true, DoubleQuotedStrings = false, MysqlComments = true },
        new() { BackslashEscapes = false, DoubleQuotedStrings = true, MysqlComments = true },
        new() { BackslashEscapes = false, DoubleQuotedStrings = false, MysqlComments = true },
        new() { BackslashEscapes = false, EStrings = true, DollarQuotes = true, NestedComments = true },
        new() { BackslashEscapes = true, EStrings = true, DollarQuotes = true, NestedComments = true },
        new() { NestedComments = true, Brackets = true, UnicodeLettersOnly = true, TsqlLiterals = true },
        new() { Brackets = true },
    ];

    /// <summary>How a SQL text is read when the dialect is not known: doubled quotes only, <c>--</c> and <c>/* ... */</c> comments.</summary>
    internal static readonly SqlReading StandardReading = new();

    /// <summary>
    /// The one reading that splits a batch of a dialect: Postgres with <c>standard_conforming_strings</c> (the default),
    /// SQL Server, MySQL with its default <c>sql_mode</c>, SQLite; the standard reading for no dialect.
    /// </summary>
    internal static SqlReading ReadingFor(DataExplorerDialect? dialect) => dialect switch
    {
        DataExplorerDialect.Postgres => Readings[4],
        DataExplorerDialect.Mssql => Readings[6],
        DataExplorerDialect.Mysql => Readings[0],
        DataExplorerDialect.Sqlite => Readings[7],
        _ => StandardReading,
    };

    /// <summary>
    /// The readings a source of this dialect is read under: the one of SQL Server for <c>mssql</c>, the two PostgreSQL ones, the four MySQL ones, SQLite's,
    /// and every reading when the dialect is not known. What a database runs is what ITS readings see; a character that only another dialect's reading
    /// reads as part of a name or a comment is no hit for it.
    /// </summary>
    internal static SqlReading[] ReadingsFor(DataExplorerDialect? dialect) => dialect switch
    {
        DataExplorerDialect.Mssql => [Readings[6]],
        DataExplorerDialect.Postgres => [Readings[4], Readings[5]],
        DataExplorerDialect.Mysql => Readings[..4],
        DataExplorerDialect.Sqlite => [Readings[7]],
        _ => Readings,
    };

    /// <summary>The index after the string whose opening quote is at <paramref name="i"/> (a doubled quote is an escape); the end when not closed.</summary>
    internal static int SkipString(string sql, int i, char quote, bool backslashEscapes)
    {
        i++;
        while (i < sql.Length)
        {
            if (sql[i] == quote && i + 1 < sql.Length && sql[i + 1] == quote) i += 2;
            else if (backslashEscapes && sql[i] == '\\') i += 2;
            else if (sql[i] == quote) return i + 1;
            else i++;
        }
        return sql.Length;
    }

    /// <summary>The index after the <c>/* ... */</c> comment starting at <paramref name="i"/>.</summary>
    internal static int SkipBlockComment(string sql, int i, bool nested)
    {
        var depth = 0;
        while (i < sql.Length)
        {
            if (StartsWith(sql, "/*", i) && (nested || depth == 0))
            {
                depth++;
                i += 2;
            }
            else if (StartsWith(sql, "*/", i))
            {
                depth--;
                i += 2;
                if (depth == 0) return i;
            }
            else
            {
                i++;
            }
        }
        return sql.Length;
    }

    private static bool StartsWith(string text, string prefix, int at) =>
        at + prefix.Length <= text.Length && string.CompareOrdinal(text, at, prefix, 0, prefix.Length) == 0;

    /// <summary>The name quoted at <paramref name="i"/> (<c>"a""b"</c>, <c>[a]]b]</c>: a doubled closing character is an escape) and the index after it.</summary>
    internal static (string Name, int End) QuotedIdentifier(string sql, int i, char close)
    {
        var name = new StringBuilder();
        var j = i + 1;
        while (j < sql.Length)
        {
            var end = sql.IndexOf(close, j);
            if (end < 0)
            {
                name.Append(sql, j, sql.Length - j);
                return (name.ToString(), sql.Length);
            }
            name.Append(sql, j, end - j);
            if (end + 1 < sql.Length && sql[end + 1] == close)
            {
                name.Append(close);
                j = end + 2;
                continue;
            }
            return (name.ToString(), end + 1);
        }
        return (name.ToString(), sql.Length);
    }

    /// <summary>The length of the MySQL executable comment opener (<c>/*!</c>, <c>/*M!</c>, with an optional version) at <paramref name="i"/>, or 0.</summary>
    internal static int MySqlExecutableCommentLength(string sql, int i)
    {
        if (!StartsWith(sql, "/*", i)) return 0;
        var j = i + 2;
        if (j < sql.Length && sql[j] == 'M') j++;
        if (j >= sql.Length || sql[j] != '!') return 0;
        j++;
        // MySQL reads exactly five digits as the version (`/*!80000 ...` runs on 8.4; `/*!800001` is the version 80000 and the code `1`, `/*!8000 1` is all code):
        // fewer than five digits are code (verified on MySQL 8.4)
        if (j + 5 <= sql.Length && JsText.IsAsciiDigit(sql[j]) && JsText.IsAsciiDigit(sql[j + 1]) && JsText.IsAsciiDigit(sql[j + 2])
            && JsText.IsAsciiDigit(sql[j + 3]) && JsText.IsAsciiDigit(sql[j + 4])) j += 5;
        return j - i;
    }

    /// <summary>The length of a Postgres dollar quote tag (<c>$$</c>, <c>$tag$</c>) at <paramref name="i"/>, or 0.</summary>
    private static int DollarTagLength(string sql, int i)
    {
        var j = i + 1;
        if (j < sql.Length && (JsText.IsAsciiLetter(sql[j]) || sql[j] == '_' || sql[j] >= 0x80))
        {
            j++;
            while (j < sql.Length && (JsText.IsAsciiLetter(sql[j]) || JsText.IsAsciiDigit(sql[j]) || sql[j] == '_' || sql[j] >= 0x80)) j++;
        }
        return j < sql.Length && sql[j] == '$' ? j + 1 - i : 0;
    }

    private static bool IsAsciiWordStart(int c) => (c >= 65 && c <= 90) || (c >= 97 && c <= 122) || c == 95;

    private static bool IsAsciiWordPart(int c) => IsAsciiWordStart(c) || (c >= 48 && c <= 57) || c == 36;

    /// <summary>The length in code units of the character at <paramref name="i"/>: 2 for a surrogate pair, else 1.</summary>
    private static int CodePointLength(string sql, int i)
    {
        var c = sql[i];
        if (char.IsHighSurrogate(c) && i + 1 < sql.Length && char.IsLowSurrogate(sql[i + 1])) return 2;
        return 1;
    }

    /// <summary>The code point at <paramref name="i"/> (JavaScript's <c>codePointAt</c>: a lone surrogate is its own value).</summary>
    private static int CodePointAt(string sql, int i) =>
        CodePointLength(sql, i) == 2 ? char.ConvertToUtf32(sql[i], sql[i + 1]) : sql[i];

    private static bool IsLetterAt(string sql, int i) => Rune.TryGetRuneAt(sql, i, out var rune) && Rune.IsLetter(rune);

    private static bool IsLetterOrNumberAt(string sql, int i) => Rune.TryGetRuneAt(sql, i, out var rune) && (Rune.IsLetter(rune) || Rune.IsNumber(rune));

    /// <summary>Whether the character at <paramref name="i"/> is a currency symbol (Unicode category Sc).</summary>
    private static bool IsCurrencyAt(string sql, int i) =>
        i >= 0 && i < sql.Length && Rune.TryGetRuneAt(sql, i, out var rune) && Rune.GetUnicodeCategory(rune) == UnicodeCategory.CurrencySymbol;

    /// <summary>The fullwidth and halfwidth forms (U+FF00 to U+FFEF): SQL Server (width-insensitive collations) resolves them to the plain letter, other databases do not.</summary>
    private static bool IsFullwidthCode(int c) => c >= 0xff00 && c <= 0xffef;

    /// <summary>
    /// ASCII white space for a character code: space, tab, line feed, vertical tab, form feed, carriage return. (Never a Unicode space: databases
    /// disagree on those, and the policy refuses a text that holds one outside a string.)
    /// </summary>
    internal static bool IsSpaceCode(int c) => c == 32 || (c >= 9 && c <= 13);

    /// <summary>
    /// Whether the <c>--</c> at <paramref name="i"/> starts a MySQL comment: at the end of the text, or before a character MySQL tests with
    /// <c>my_isspace</c> or <c>my_iscntrl</c> on the first BYTE: an ASCII space, tab, line feed, carriage return or other control character (up to
    /// U+0020, and U+007F). A non-ASCII space (U+00A0, U+3000, U+FEFF, U+2028, ...) is no such character, so <c>-- x UNION SELECT 2</c> runs the UNION on MySQL.
    /// </summary>
    internal static bool MysqlDashComment(string sql, int i)
    {
        if (i + 2 >= sql.Length) return true;
        int c = sql[i + 2];
        return c <= 32 || c == 127;
    }

    /// <summary>
    /// Splits SQL into words, quoted identifiers and punctuation; comments and string literals are dropped, so keywords
    /// inside them do not count. A <c>"..."</c> string (MySQL without <c>ANSI_QUOTES</c>) stays a single name token, so it
    /// never hides a keyword and still names what it quotes. <paramref name="executableComments"/> <c>false</c> reads
    /// MySQL's <c>/*! ... */</c> as the comment it is to every other database (the splitter keeps one whole); the checks
    /// leave it on, since MySQL runs its text. Words are upper-cased on ASCII letters only (<see cref="JsText.AsciiUpper"/>).
    /// <paramref name="keepLiterals"/> <c>true</c> keeps the strings and numbers as <see cref="SqlTokenKind.Literal"/> tokens (<c>Value</c> <c>S</c> or <c>N</c>, <c>Raw</c> the text) for the recogniser of restricted sources.
    /// </summary>
    internal static SqlTokenList Tokenize(string sql, SqlReading? reading = null, bool executableComments = true, bool keepLiterals = false)
    {
        reading ??= Readings[0];
        var tokens = new SqlTokenList { Reading = reading };
        // The first character the policy cannot classify (see UnclassifiedCharacterOf); the text goes on being read
        void Flag(int index) => tokens.Unclassified ??= new UnclassifiedCharacter(index, CodePointAt(sql, index));
        var length = sql.Length;
        var i = 0;
        // A number or a string literal was skipped since the last token (the next token follows a complete operand)
        var literal = false;
        var tsqlReading = reading.TsqlLiterals;
        void Push(SqlToken token)
        {
            if (tsqlReading) token.Tsql = true;
            if (literal) token.LiteralBefore = true;
            literal = false;
            tokens.Add(token);
        }
        void MarkStringNext()
        {
            if (tokens.Count > 0)
            {
                tokens[^1].StringNext = true;
                tokens[^1].LiteralNext = true;
            }
            literal = true;
        }
        // Inside MySQL's /*! ... */: its closing `*/` is no punctuation (MySQL drops it, so `/*!LOAD_FILE*/(x)` calls LOAD_FILE)
        var inExecutableComment = false;
        while (i < length)
        {
            int code = sql[i];
            var nextCode = i + 1 < length ? sql[i + 1] : -1;
            if (inExecutableComment && code == 42 && nextCode == 47)
            {
                inExecutableComment = false;
                i += 2;
                continue;
            }
            if (code == 45 && nextCode == 45 && (!reading.MysqlComments || MysqlDashComment(sql, i)))
            {
                // Line comment (MySQL needs a space, a control character or the end of the text after `--`: `1--1` is 1 - -1, and
                // `--` before a non-ASCII space (U+00A0, U+3000, ...) is NOT a comment: MySQL reads that character as a name)
                while (i < length && sql[i] != 10) i++;
                continue;
            }
            if (code == 35 && reading.MysqlComments)
            {
                // MySQL line comment (`#t` is a SQL Server temp table, `#` a Postgres operator)
                while (i < length && sql[i] != 10) i++;
                continue;
            }
            if (code == 47 && nextCode == 42)
            {
                // MySQL runs the text of /*! ... */
                var executable = reading.MysqlComments && executableComments ? MySqlExecutableCommentLength(sql, i) : 0;
                if (executable > 0) inExecutableComment = true;
                i = executable > 0 ? i + executable : SkipBlockComment(sql, i, reading.NestedComments);
                continue;
            }
            if (code == 34 && reading.DoubleQuotedStrings)
            {
                // A string here, but every other dialect reads a name, and a string cannot stand where a table or a
                // column does: kept as that name, so FROM "Users" u WHERE ... still names the table, not WHERE or u
                var end = SkipString(sql, i, '"', reading.BackslashEscapes);
                var name = sql[(i + 1)..Math.Max(i + 1, end - 1)].Replace("\"\"", "\"", StringComparison.Ordinal);
                Push(new SqlToken(SqlTokenKind.Ident, name, name, i, end) { Dq = true });
                i = end;
                continue;
            }
            if (code == 39)
            {
                MarkStringNext();
                var stringEnd = SkipString(sql, i, '\'', reading.BackslashEscapes);
                if (keepLiterals) tokens.Add(new SqlToken(SqlTokenKind.Literal, "S", sql[i..stringEnd], i, stringEnd));
                i = stringEnd;
                continue;
            }
            if (code == 36 && reading.DollarQuotes)
            {
                // Postgres dollar-quoted string: $tag$ ... $tag$
                var tagLength = DollarTagLength(sql, i);
                if (tagLength > 0)
                {
                    MarkStringNext();
                    var tag = sql.Substring(i, tagLength);
                    var end = sql.IndexOf(tag, i + tagLength, StringComparison.Ordinal);
                    var stop = end < 0 ? length : end + tagLength;
                    if (keepLiterals) tokens.Add(new SqlToken(SqlTokenKind.Literal, "S", sql[i..stop], i, stop));
                    i = stop;
                    continue;
                }
            }
            if (code == 34 || code == 96 || (code == 91 && reading.Brackets))
            {
                var (name, end) = QuotedIdentifier(sql, i, code == 91 ? ']' : sql[i]);
                Push(new SqlToken(SqlTokenKind.Ident, name, name, i, end));
                i = end;
                continue;
            }
            // Under MySQL a `$` starts a name (`$1`, `$a` are columns; verified on 8.4), under the other readings it is a parameter, a dollar quote or money
            var wordStart = IsAsciiWordStart(code) || (code == 36 && reading.MysqlComments) || (code >= 0x80 && (!reading.UnicodeLettersOnly || IsLetterAt(sql, i)));
            if (wordStart)
            {
                // Names may hold non-ASCII letters (`cafe` with an accent): one name, not punctuation before a quote. A
                // character outside the BMP (an emoji) is one code point, one step: never two lone surrogate halves.
                // A character from U+0080 up that is no letter (a no-break space, a zero-width character, a symbol) or is a fullwidth
                // form is no name character on every database alike (SQL Server reads some of them as white space, MySQL and
                // PostgreSQL as part of a name): unclassified
                if (code >= 0x80 && (!IsLetterAt(sql, i) || IsFullwidthCode(code))) Flag(i);
                var j = i + CodePointLength(sql, i);
                while (j < length)
                {
                    int c = sql[j];
                    if (IsAsciiWordPart(c))
                    {
                        j++;
                    }
                    else if (c >= 0x80 && IsLetterOrNumberAt(sql, j))
                    {
                        if (IsFullwidthCode(c)) Flag(j);
                        j += CodePointLength(sql, j);
                    }
                    else
                    {
                        break;
                    }
                }
                var raw = sql[i..j];
                if (reading.EStrings && (raw == "E" || raw == "e") && j < length && sql[j] == '\'')
                {
                    // Postgres escape string: E'it\'s'
                    MarkStringNext();
                    var eStop = SkipString(sql, j, '\'', true);
                    if (keepLiterals) tokens.Add(new SqlToken(SqlTokenKind.Literal, "S", sql[i..eStop], i, eStop));
                    i = eStop;
                    continue;
                }
                Push(new SqlToken(SqlTokenKind.Word, JsText.AsciiUpper(raw), raw, i, j));
                i = j;
                continue;
            }
            // The white space of every database: space, tab, line feed, carriage return. Any other control character, and any
            // character from U+0080 up that no rule above took as part of a name, is read differently by the databases
            // (SQL Server skips most of them as white space, MySQL reads them as part of a name): unclassified
            if (code < 32 && code != 9 && code != 10 && code != 13)
            {
                Flag(i);
            }
            else if (code == 127 || code >= 0x80)
            {
                if (!(reading.TsqlLiterals && IsCurrencyAt(sql, i) && MoneyDigitsFollow(sql, i + 1))) Flag(i);
            }
            if (code == 32 || code == 9 || code == 10 || code == 13)
            {
                i++;
                continue;
            }
            var numberEnd = NumberAt(sql, i, code, nextCode, reading);
            if (numberEnd > i && reading.MysqlComments && code >= 48 && code <= 57 && DigitsStartName(sql, i, numberEnd))
            {
                // MySQL: a name may start with digits (`9logs`, `2fa_secret`, `1e`, `0x1Fz`) when they are not a whole number: one name
                var j = numberEnd;
                while (j < length)
                {
                    int c = sql[j];
                    if (IsAsciiWordPart(c)) j++;
                    else if (c >= 0x80 && IsLetterOrNumberAt(sql, j)) j += CodePointLength(sql, j);
                    else break;
                }
                var raw = sql[i..j];
                Push(new SqlToken(SqlTokenKind.Word, JsText.AsciiUpper(raw), raw, i, j));
                i = j;
                continue;
            }
            if (numberEnd > i)
            {
                // A numeric literal is ONE literal (`1.5`, `1.`, `.5`, `$1.5`, `1e5`, `0x1F`): no `.` token is left to look like a qualifier
                if (tokens.Count > 0) tokens[^1].LiteralNext = true;
                literal = true;
                if (keepLiterals) tokens.Add(new SqlToken(SqlTokenKind.Literal, "N", sql[i..numberEnd], i, numberEnd));
                i = numberEnd;
                continue;
            }
            // Punctuation; a character outside the BMP is one token
            var width = CodePointLength(sql, i);
            var punct = width == 1 ? sql[i].ToString() : sql.Substring(i, width);
            Push(new SqlToken(SqlTokenKind.Punct, punct, punct, i, i + width));
            i += width;
        }
        return tokens;
    }

    private static bool IsDigit(int c) => c >= 48 && c <= 57;

    private static bool IsHexDigit(int c) => IsDigit(c) || (c >= 97 && c <= 102) || (c >= 65 && c <= 70);

    private static int CodeAt(string sql, int i) => i >= 0 && i < sql.Length ? sql[i] : -1;

    /// <summary>
    /// The index after the numeric literal starting at <paramref name="i"/>, or <paramref name="i"/> when none starts there: digits with an
    /// optional <c>.</c> and digits (<c>1.5</c>, <c>1.</c>), a leading dot (<c>.5</c>, only where no name or closing bracket stands right
    /// before it: <c>t.5</c> is not a number), an exponent (<c>1e5</c>, <c>1.5E-3</c>), hex (<c>0x1F</c>) and SQL Server money (<c>$1.5</c>).
    /// The whole text is one literal, so the dot of a decimal is never punctuation that could read as the qualifier of the word after it.
    /// Under <see cref="SqlReading.TsqlLiterals"/> (SQL Server) the exponent digits are optional (<c>1e</c>, <c>1e+</c>, <c>1.5e-</c> are complete floats,
    /// verified on SQL Server: <c>SELECT 1eSELECT 2</c> returns two result sets) and any currency symbol is a money prefix (<c>£5</c>, <c>€.5</c>).
    /// </summary>
    private static int NumberAt(string sql, int i, int code, int nextCode, SqlReading reading)
    {
        var j = i;
        if (code == 36 || (reading.TsqlLiterals && code >= 0x80 && IsCurrencyAt(sql, i)))
        {
            // money, not the `$` of a name or a dollar quote (that one is read before)
            var width = code == 36 ? 1 : CodePointLength(sql, i);
            if (!MoneyDigitsFollow(sql, i + width) || (code == 36 && i > 0 && IsAsciiWordPart(sql[i - 1]))) return i;
            j = i + width;
            if (CodeAt(sql, j) == 46)
            {
                // `$.5`
                j++;
                while (j < sql.Length && IsDigit(sql[j])) j++;
                return j;
            }
        }
        else if (code == 46)
        {
            if (!IsDigit(nextCode)) return i;
            var before = i > 0 ? sql[i - 1] : -1;
            if (IsAsciiWordPart(before) || before == 41 || before == 93 || before == 34 || before == 96 || before >= 0x80) return i;
        }
        else if (!IsDigit(code))
        {
            return i;
        }
        if (code == 48 && (nextCode == 120 || nextCode == 88))
        {
            j = i + 2;
            while (j < sql.Length && IsHexDigit(sql[j])) j++;
            return j;
        }
        while (j < sql.Length && IsDigit(sql[j])) j++;
        if (CodeAt(sql, j) == 46 && code != 46)
        {
            j++;
            while (j < sql.Length && IsDigit(sql[j])) j++;
        }
        else if (code == 46)
        {
            j = i + 1;
            while (j < sql.Length && IsDigit(sql[j])) j++;
        }
        var e = CodeAt(sql, j);
        if (e == 101 || e == 69)
        {
            var k = j + 1;
            if (CodeAt(sql, k) == 43 || CodeAt(sql, k) == 45) k++;
            if (IsDigit(CodeAt(sql, k)))
            {
                while (k < sql.Length && IsDigit(sql[k])) k++;
                j = k;
            }
            else if (reading.TsqlLiterals)
            {
                j = k;
            }
        }
        return j;
    }

    /// <summary>Whether digits follow at <paramref name="i"/> (<c>5</c>, <c>.5</c>): what makes a currency symbol a money prefix.</summary>
    private static bool MoneyDigitsFollow(string sql, int i)
    {
        var c = CodeAt(sql, i);
        return IsDigit(c) || (c == 46 && IsDigit(CodeAt(sql, i + 1)));
    }

    /// <summary>
    /// Whether <c>sql[i..numberEnd)</c>, a number a MySQL reading found, is the start of a NAME instead: only digits (or <c>0x</c>/<c>0b</c> and hex
    /// digits) followed by a name character (<c>9logs</c>, <c>2fa_secret</c>, <c>1e</c>, <c>0x1Fz</c>). A number with a fraction or an exponent
    /// (<c>1e5abc</c>, <c>1.5abc</c>) is a number and an alias.
    /// </summary>
    private static bool DigitsStartName(string sql, int i, int numberEnd)
    {
        var next = CodeAt(sql, numberEnd);
        if (!(next >= 0 && (IsAsciiWordPart(next) || next >= 0x80))) return false;
        var text = sql.AsSpan(i, numberEnd - i);
        var allDigits = true;
        foreach (var ch in text) if (!IsDigit(ch)) { allDigits = false; break; }
        if (allDigits) return true;
        if (text.Length >= 2 && text[0] == '0' && (text[1] == 'x' || text[1] == 'X'))
        {
            for (var k = 2; k < text.Length; k++) if (!IsHexDigit(text[k])) return false;
            return true;
        }
        return false;
    }

    /// <summary>Words that cannot be what a dot qualifies: an operator or clause word expects an operand after it.</summary>
    private static readonly HashSet<string> NotAQualifierWords = new(StringComparer.Ordinal)
    {
        "SELECT", "DISTINCT", "ALL", "BY", "WHERE", "AND", "OR", "NOT", "ON", "HAVING", "WHEN", "THEN", "ELSE", "CASE", "BETWEEN",
        "LIKE", "ILIKE", "IS", "IN", "FROM", "JOIN", "AS", "UNION", "EXCEPT", "INTERSECT", "SET", "VALUES", "INTO", "TOP",
    };

    /// <summary>
    /// Whether the token at <paramref name="k"/> is a <c>.</c> that qualifies the name after it: it follows a name (a word that is no
    /// operator or clause word, a quoted identifier) or a closing <c>)</c> or <c>]</c>, with no literal between (a <c>.</c> after a number
    /// qualifies nothing, so the word after it is no name). The one rule every check that reads "the previous token is <c>.</c>" uses.
    /// </summary>
    internal static bool IsQualifierDot(List<SqlToken> tokens, int k)
    {
        if (k < 1 || k >= tokens.Count) return false;
        var dot = tokens[k];
        if (dot.Kind != SqlTokenKind.Punct || dot.Value != "." || dot.LiteralBefore) return false;
        var before = tokens[k - 1];
        if (before.Kind == SqlTokenKind.Ident) return true;
        if (before.Kind == SqlTokenKind.Punct) return before.Value == ")" || before.Value == "]";
        return !NotAQualifierWords.Contains(before.Value);
    }

    /// <summary>A carriage return not followed by a newline: Postgres ends a <c>--</c> comment there, the other databases do not.</summary>
    internal static bool HasLoneCarriageReturn(string text)
    {
        var at = text.IndexOf('\r');
        while (at >= 0)
        {
            if (at + 1 >= text.Length || text[at + 1] != '\n') return true;
            at = text.IndexOf('\r', at + 1);
        }
        return false;
    }

    /// <summary>Postgres identifiers with Unicode escapes (<c>U&amp;"\0065mail"</c>, <c>UESCAPE</c>).</summary>
    internal static bool HasUnicodeIdentifier(string text) =>
        text.Contains("U&\"", StringComparison.Ordinal) || text.Contains("u&\"", StringComparison.Ordinal);

    private sealed record TokenSets(string Query, SqlTokenList[] Sets);

    private static volatile TokenSets? _lastTokenSets;

    /// <summary>The tokens of a query under each of <see cref="Readings"/>, in that order (read once, shared by the checks of one query).</summary>
    internal static SqlTokenList[] TokenSetsOf(string query)
    {
        // The checks of one request read the same text one after another: the last text read is kept (the tokens are never changed)
        var last = _lastTokenSets;
        if (last is not null && string.Equals(last.Query, query, StringComparison.Ordinal)) return last.Sets;
        var sets = Readings.Select(reading => Tokenize(query, reading)).ToArray();
        _lastTokenSets = new TokenSets(query, sets);
        return sets;
    }

    /// <summary>Whether these tokens (a statement, a whole text) were read the way SQL Server reads: the tokens of any other reading are no judge of what SQL Server runs.</summary>
    internal static bool IsTsqlTokens(IReadOnlyList<SqlToken> tokens) => tokens.Count > 0 && tokens[0].Tsql;

    /// <summary>
    /// The first character of a text, under any reading, that no database reads the same way and the policy therefore cannot classify: a Unicode
    /// space or a zero-width character, a control character other than tab, line feed, carriage return and space, a fullwidth form, a symbol, a
    /// combining mark or any other non-letter from U+0080 up, outside strings, quoted names and comments. With a <paramref name="dialect"/>, only
    /// the readings of that database count (<see cref="ReadingsFor"/>). Inside strings and quoted names they are fine. Null when there is none.
    /// </summary>
    internal static UnclassifiedCharacter? UnclassifiedCharacterOf(IEnumerable<List<SqlToken>> tokenSets, DataExplorerDialect? dialect)
    {
        UnclassifiedCharacter? first = null;
        var readings = dialect is null ? null : ReadingsFor(dialect);
        foreach (var tokens in tokenSets)
        {
            var list = tokens as SqlTokenList;
            if (readings is not null && list?.Reading is not null && !readings.Contains(list.Reading)) continue;
            var here = list?.Unclassified;
            if (here is not null && (first is null || here.Value.Index < first.Value.Index)) first = here;
        }
        return first;
    }

    private static readonly Dictionary<int, string> CharacterNames = new()
    {
        [0] = "NUL", [0xa0] = "NO-BREAK SPACE", [0xad] = "SOFT HYPHEN", [0x85] = "NEXT LINE", [0x1680] = "OGHAM SPACE MARK", [0x200b] = "ZERO WIDTH SPACE",
        [0x200c] = "ZERO WIDTH NON-JOINER", [0x200d] = "ZERO WIDTH JOINER", [0x2028] = "LINE SEPARATOR", [0x2029] = "PARAGRAPH SEPARATOR",
        [0x202f] = "NARROW NO-BREAK SPACE", [0x205f] = "MEDIUM MATHEMATICAL SPACE", [0x2060] = "WORD JOINER", [0x3000] = "IDEOGRAPHIC SPACE", [0xfeff] = "ZERO WIDTH NO-BREAK SPACE",
    };

    /// <summary>The sentence that names an unclassified character and where it is (<c>U+00A0 (NO-BREAK SPACE) at position 13</c>).</summary>
    internal static string DescribeUnclassified(UnclassifiedCharacter found)
    {
        var cp = found.CodePoint;
        var hex = cp.ToString("X4", System.Globalization.CultureInfo.InvariantCulture);
        string? name;
        if (!CharacterNames.TryGetValue(cp, out name))
        {
            name = cp < 32 || cp == 127 ? "control character" : cp >= 0xff00 && cp <= 0xffef ? "fullwidth form" : cp >= 0x2000 && cp <= 0x200a ? "SPACE" : null;
        }
        return $"U+{hex}{(name is not null ? $" ({name})" : string.Empty)} at position {found.Index + 1}";
    }

    /// <summary>Whether <paramref name="sql"/> holds only whitespace and comments under <paramref name="reading"/> (nothing a database would run).</summary>
    internal static bool IsBlank(string sql, SqlReading reading)
    {
        var i = 0;
        while (i < sql.Length)
        {
            var c = sql[i];
            var next = i + 1 < sql.Length ? sql[i + 1] : '\0';
            var hasNext = i + 1 < sql.Length;
            if (IsSpaceCode(c))
            {
                i++;
            }
            else if (c == '-' && hasNext && next == '-' && (!reading.MysqlComments || MysqlDashComment(sql, i)))
            {
                while (i < sql.Length && sql[i] != '\n') i++;
            }
            else if (c == '#' && reading.MysqlComments)
            {
                while (i < sql.Length && sql[i] != '\n') i++;
            }
            else if (c == '/' && hasNext && next == '*' && !(reading.MysqlComments && MySqlExecutableCommentLength(sql, i) > 0))
            {
                i = SkipBlockComment(sql, i, reading.NestedComments);
            }
            else
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>Whether the <c>BEGIN</c> at <paramref name="i"/> opens a block rather than a transaction (<c>BEGIN TRAN</c>, <c>BEGIN WORK</c>, <c>BEGIN NOT DEFERRABLE</c>, a bare <c>BEGIN</c>).</summary>
    internal static bool BeginOpensBlock(List<SqlToken> tokens, int i)
    {
        var next = At(tokens, i + 1);
        if (next is null || IsPunct(next, ";")) return false;
        if (IsWord(next, "NOT") && IsWord(At(tokens, i + 2), "DEFERRABLE")) return false;
        return !(next.Kind == SqlTokenKind.Word && SqlLists.SqlBeginTransactionWords.Contains(next.Value));
    }

    /// <summary>
    /// Whether the first tokens of a statement start a routine or a block: <c>CREATE</c>/<c>ALTER</c> (with <c>OR REPLACE</c>,
    /// <c>OR ALTER</c>, <c>DEFINER=...</c>, <c>TEMP</c>, ...) of a procedure, function, trigger, event, package or rule;
    /// <c>BEGIN</c> that is not <c>BEGIN TRANSACTION</c>, <c>BEGIN TRAN</c>, <c>BEGIN WORK</c> or a bare <c>BEGIN</c>. The
    /// body of these holds <c>;</c> that do not end the statement, so splitting at them would run the rest of the body
    /// now, as statements of their own. PostgreSQL's <c>DO</c> is not in the list: its body is a string (a dollar quote)
    /// the tokenizer already keeps whole.
    /// </summary>
    internal static bool StartsRoutine(List<SqlToken> head)
    {
        if (head.Count == 0) return false;
        var first = head[0];
        if (first.Kind != SqlTokenKind.Word) return false;
        if (first.Value == "BEGIN") return BeginOpensBlock(head, 0);
        if (first.Value != "CREATE" && first.Value != "ALTER") return false;
        for (var i = 1; i < head.Count; i++)
        {
            var t = head[i];
            if (IsPunct(t, "(")) return false;
            if (t.Kind != SqlTokenKind.Word) continue;
            if (SqlLists.SqlRoutineWords.Contains(t.Value)) return true;
            if (SqlLists.SqlNotRoutineWords.Contains(t.Value)) return false;
        }
        return false;
    }

    /// <summary>The token at <paramref name="i"/>, or null past the end (JavaScript's <c>tokens[i]</c>).</summary>
    internal static SqlToken? At(IReadOnlyList<SqlToken> tokens, int i) => i >= 0 && i < tokens.Count ? tokens[i] : null;

    internal static bool IsWord(SqlToken? t, string value) => t is not null && t.Kind == SqlTokenKind.Word && t.Value == value;

    internal static bool IsPunct(SqlToken? t, string value) => t is not null && t.Kind == SqlTokenKind.Punct && t.Value == value;

    internal static bool IsNameToken(SqlToken? t) => t is not null && (t.Kind == SqlTokenKind.Ident || t.Kind == SqlTokenKind.Word);

    /// <summary>The index after the parentheses opening at <paramref name="i"/>; -1 when they are not closed.</summary>
    internal static int SkipParentheses(List<SqlToken> tokens, int i)
    {
        var level = 0;
        for (; i < tokens.Count; i++)
        {
            if (IsPunct(tokens[i], "(")) level++;
            else if (IsPunct(tokens[i], ")") && --level == 0) return i + 1;
        }
        return -1;
    }
}
