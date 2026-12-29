using System.Text;

namespace Qodalis.Server.Abstractions.DataExplorer;

/// <summary>
/// The one reader of a Redis command line, shared by the Redis provider and the data explorer policy, so the text the policy
/// checks is the text the provider runs.
/// </summary>
public static class RedisWords
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    /// <summary>
    /// The words of a Redis command, split with redis-cli's quoting rules. Blanks separate words; a quote groups and its text is
    /// joined with what touches it. In double quotes a backslash escapes: <c>\"</c>, <c>\\</c>, <c>\n</c>, <c>\r</c>, <c>\t</c>,
    /// <c>\b</c>, <c>\a</c> and <c>\xHH</c> (a byte, two hex digits; a run of them is read as UTF-8), and any other backslash pair
    /// is the character after the backslash. In single quotes everything is literal except <c>\'</c> (a quote) and <c>\\</c> (a
    /// backslash). Outside quotes a backslash is literal. An unterminated quote runs to the end of the text, and an empty word
    /// (<c>""</c>) is left out.
    /// </summary>
    /// <param name="query">The command line.</param>
    public static List<string> Of(string query)
    {
        var words = new List<string>();
        var text = TrimJs(query);
        var word = new StringBuilder();
        char? quote = null;
        var bytes = new List<byte>();

        void Flush()
        {
            if (bytes.Count == 0) return;
            try
            {
                word.Append(StrictUtf8.GetString([.. bytes]));
            }
            catch (DecoderFallbackException)
            {
                foreach (var b in bytes) word.Append((char)b);
            }
            bytes.Clear();
        }

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quote is not null)
            {
                if (c == quote)
                {
                    Flush();
                    quote = null;
                }
                else if (c == '\\' && i + 1 < text.Length)
                {
                    var next = text[i + 1];
                    if (quote == '\'')
                    {
                        if (next is '\'' or '\\')
                        {
                            word.Append(next);
                            i++;
                        }
                        else word.Append(c);
                    }
                    else if (next == 'x' && i + 3 < text.Length && IsHex(text[i + 2]) && IsHex(text[i + 3]))
                    {
                        bytes.Add(Convert.ToByte(text.Substring(i + 2, 2), 16));
                        i += 3;
                    }
                    else
                    {
                        Flush();
                        i++;
                        word.Append(next switch { 'n' => '\n', 'r' => '\r', 't' => '\t', 'b' => '\b', 'a' => '\a', _ => next });
                    }
                }
                else
                {
                    Flush();
                    word.Append(c);
                }
            }
            else if (c is '"' or '\'')
            {
                quote = c;
            }
            else if (IsJsSpace(c))
            {
                if (word.Length > 0) words.Add(word.ToString());
                word.Clear();
            }
            else
            {
                word.Append(c);
            }
        }
        Flush();
        if (word.Length > 0) words.Add(word.ToString());
        return words;
    }

    private static bool IsHex(char c) => c is (>= '0' and <= '9') or (>= 'a' and <= 'f') or (>= 'A' and <= 'F');

    /// <summary>JavaScript's <c>\s</c> (not U+0085, which .NET counts as white space).</summary>
    private static bool IsJsSpace(char c)
    {
        if (c <= 0x20) return c == 0x20 || (c >= 0x09 && c <= 0x0d);
        return c == 0xa0 || c == 0x1680 || (c >= 0x2000 && c <= 0x200a) || c == 0x2028 || c == 0x2029
            || c == 0x202f || c == 0x205f || c == 0x3000 || c == 0xfeff;
    }

    private static string TrimJs(string text)
    {
        var start = 0;
        var end = text.Length;
        while (start < end && IsJsSpace(text[start])) start++;
        while (end > start && IsJsSpace(text[end - 1])) end--;
        return text[start..end];
    }
}
