using System.Globalization;
using System.Text;

namespace Qodalis.Server.Services.DataExplorerPolicyParts;

/// <summary>
/// The JavaScript string rules the policy was written against, for the places where .NET differs: which characters
/// are white space (<c>\s</c>, <c>trim</c>), what upper-casing and lower-casing do to the few characters that change
/// length or map to ASCII, and the strict <c>decodeURIComponent</c>. Always ordinal and culture-free.
/// </summary>
internal static class JsText
{
    /// <summary>JavaScript's <c>\s</c> and the characters <c>String.prototype.trim</c> removes (not U+0085, which .NET counts as white space).</summary>
    internal static bool IsSpace(char c)
    {
        if (c <= 0x20) return c == 0x20 || (c >= 0x09 && c <= 0x0d);
        return c == 0xa0 || c == 0x1680 || (c >= 0x2000 && c <= 0x200a) || c == 0x2028 || c == 0x2029
            || c == 0x202f || c == 0x205f || c == 0x3000 || c == 0xfeff;
    }

    /// <summary><see cref="IsSpace(char)"/> for a character code.</summary>
    internal static bool IsSpace(int c) => c >= 0 && c <= 0xffff && IsSpace((char)c);

    internal static string Trim(string text)
    {
        var start = 0;
        var end = text.Length;
        while (start < end && IsSpace(text[start])) start++;
        while (end > start && IsSpace(text[end - 1])) end--;
        return start == 0 && end == text.Length ? text : text[start..end];
    }

    internal static string TrimStart(string text)
    {
        var start = 0;
        while (start < text.Length && IsSpace(text[start])) start++;
        return start == 0 ? text : text[start..];
    }

    internal static bool IsAscii(string text)
    {
        foreach (var c in text) if (c >= 0x80) return false;
        return true;
    }

    internal static bool IsAsciiDigit(char c) => c >= '0' && c <= '9';

    internal static bool IsAsciiLetter(char c) => (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z');

    /// <summary>JavaScript's <c>\w</c>: ASCII letters, digits and underscore.</summary>
    internal static bool IsWordChar(char c) => IsAsciiLetter(c) || IsAsciiDigit(c) || c == '_';

    /// <summary>
    /// ASCII-only upper-casing, the ONE fold every keyword comparison of the policy uses (Node <c>asciiUpper</c>): SQL Server, PostgreSQL,
    /// MySQL and SQLite match keywords on ASCII letters only, so <c>ſ</c> (U+017F), <c>ı</c> (U+0131), <c>ﬁ</c> and the Kelvin sign are ordinary
    /// letters of a name there, and must never fold to <c>S</c>, <c>I</c>, <c>FI</c> or <c>K</c> (<see cref="ToUpper"/>, and .NET's
    /// <c>ToUpperInvariant</c>, do: <c>Aſ</c> would read as <c>AS</c>).
    /// </summary>
    internal static string AsciiUpper(string text)
    {
        var at = 0;
        while (at < text.Length && !(text[at] >= 'a' && text[at] <= 'z')) at++;
        if (at == text.Length) return text;
        return string.Create(text.Length, text, static (span, source) =>
        {
            for (var i = 0; i < span.Length; i++)
            {
                var c = source[i];
                span[i] = c >= 'a' && c <= 'z' ? (char)(c - 32) : c;
            }
        });
    }

    /// <summary>ASCII-only lower-casing (function names, procedure names, catalogs, row names): see <see cref="AsciiUpper"/>.</summary>
    internal static string AsciiLower(string text)
    {
        var at = 0;
        while (at < text.Length && !(text[at] >= 'A' && text[at] <= 'Z')) at++;
        if (at == text.Length) return text;
        return string.Create(text.Length, text, static (span, source) =>
        {
            for (var i = 0; i < span.Length; i++)
            {
                var c = source[i];
                span[i] = c >= 'A' && c <= 'Z' ? (char)(c + 32) : c;
            }
        });
    }

    /// <summary>Whether the UTF-16 unit is in <c>[\p{L}\p{N}]</c> (a lone surrogate half is neither): what JavaScript's <c>/[\p{L}\p{N}]/u.test(sql[j])</c> says about one unit.</summary>
    internal static bool IsLetterOrNumberUnit(char c)
    {
        switch (char.GetUnicodeCategory(c))
        {
            case UnicodeCategory.UppercaseLetter:
            case UnicodeCategory.LowercaseLetter:
            case UnicodeCategory.TitlecaseLetter:
            case UnicodeCategory.ModifierLetter:
            case UnicodeCategory.OtherLetter:
            case UnicodeCategory.DecimalDigitNumber:
            case UnicodeCategory.LetterNumber:
            case UnicodeCategory.OtherNumber:
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// JavaScript's <c>text.normalize(form)</c>: a lone surrogate is a character of its own that stays as it is (.NET's <c>Normalize</c> throws on one),
    /// so the text is normalised in the runs between them.
    /// </summary>
    internal static string Normalize(string text, NormalizationForm form)
    {
        var lone = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1])) i++;
            else if (char.IsSurrogate(c)) lone = true;
        }
        if (!lone) return text.Normalize(form);
        var sb = new StringBuilder(text.Length);
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                i++;
                continue;
            }
            if (!char.IsSurrogate(c)) continue;
            if (i > start) sb.Append(text.Substring(start, i - start).Normalize(form));
            sb.Append(c);
            start = i + 1;
        }
        if (text.Length > start) sb.Append(text.Substring(start).Normalize(form));
        return sb.ToString();
    }

    /// <summary>
    /// The spelling a deny rule (a masked or dropped column) compares names by (Node <c>foldName</c>): ASCII text is lower-cased on ASCII
    /// letters only; anything else goes through Unicode compatibility decomposition (NFKD, <c>string.Normalize(FormKD)</c>), the combining marks
    /// (<c>\p{M}</c>) are removed, <see cref="ToLower"/> (JavaScript's <c>toLowerCase</c>), and the dotless <c>ı</c> becomes <c>i</c>.
    /// </summary>
    internal static string FoldName(string name)
    {
        // SQL Server ignores the spaces at the end of a name (`"email "` is `email`), so they are no part of the spelling a rule compares
        name = name.TrimEnd(' ');
        if (IsAscii(name)) return AsciiLower(name);
        var decomposed = Normalize(name, NormalizationForm.FormKD);
        var sb = new StringBuilder(decomposed.Length);
        for (var i = 0; i < decomposed.Length; i++)
        {
            if (char.IsHighSurrogate(decomposed[i]) && i + 1 < decomposed.Length && char.IsLowSurrogate(decomposed[i + 1]))
            {
                var rune = char.ConvertToUtf32(decomposed[i], decomposed[i + 1]);
                if (IsMark(CharUnicodeInfo.GetUnicodeCategory(rune))) { i++; continue; }
                sb.Append(decomposed[i]).Append(decomposed[i + 1]);
                i++;
                continue;
            }
            if (!char.IsSurrogate(decomposed[i]) && IsMark(char.GetUnicodeCategory(decomposed[i]))) continue;
            sb.Append(decomposed[i]);
        }
        return ToLower(sb.ToString()).Replace('\u0131', 'i');
    }

    private static bool IsMark(UnicodeCategory category) =>
        category is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;

    /// <summary><c>toLowerCase</c>: invariant, plus the Kelvin sign and the capital dotted I as JavaScript lower-cases them.</summary>
    internal static string ToLower(string text)
    {
        if (IsAscii(text)) return text.ToLowerInvariant();
        var sb = new StringBuilder(text.Length + 2);
        foreach (var c in text)
        {
            if (c == 0x212a) sb.Append('k');
            else if (c == 0x130) sb.Append('i').Append((char)0x307);
            else sb.Append(c);
        }
        return sb.ToString().ToLowerInvariant();
    }

    /// <summary><c>toUpperCase</c>: invariant, plus the characters JavaScript upper-cases to ASCII or to several characters (dotless i, long s, sharp s, the Latin ligatures).</summary>
    internal static string ToUpper(string text)
    {
        if (IsAscii(text)) return text.ToUpperInvariant();
        var sb = new StringBuilder(text.Length + 2);
        foreach (var c in text)
        {
            switch ((int)c)
            {
                case 0x131: sb.Append('I'); break;
                case 0x17f: sb.Append('S'); break;
                case 0xdf: sb.Append("SS"); break;
                case 0xfb00: sb.Append("FF"); break;
                case 0xfb01: sb.Append("FI"); break;
                case 0xfb02: sb.Append("FL"); break;
                case 0xfb03: sb.Append("FFI"); break;
                case 0xfb04: sb.Append("FFL"); break;
                case 0xfb05: sb.Append("ST"); break;
                case 0xfb06: sb.Append("ST"); break;
                default: sb.Append(c); break;
            }
        }
        return sb.ToString().ToUpperInvariant();
    }

    /// <summary>
    /// <c>decodeURIComponent</c>: every <c>%XX</c> is a byte, a run of them must be valid UTF-8; false for a
    /// <c>%</c> not followed by two hex digits and for bytes that are not UTF-8 (JavaScript throws there).
    /// </summary>
    internal static bool TryDecodeUriComponent(string text, out string decoded)
    {
        decoded = text;
        var first = text.IndexOf('%');
        if (first < 0) return true;
        var sb = new StringBuilder(text.Length);
        sb.Append(text, 0, first);
        var strict = new UTF8Encoding(false, true);
        var i = first;
        while (i < text.Length)
        {
            var c = text[i];
            if (c != '%')
            {
                sb.Append(c);
                i++;
                continue;
            }
            if (!TryHexByte(text, i, out var b)) return false;
            if (b < 0x80)
            {
                sb.Append((char)b);
                i += 3;
                continue;
            }
            int n;
            if ((b & 0xe0) == 0xc0) n = 2;
            else if ((b & 0xf0) == 0xe0) n = 3;
            else if ((b & 0xf8) == 0xf0) n = 4;
            else return false;
            var bytes = new byte[n];
            bytes[0] = (byte)b;
            var j = i + 3;
            for (var k = 1; k < n; k++)
            {
                if (j >= text.Length || text[j] != '%' || !TryHexByte(text, j, out var cont) || (cont & 0xc0) != 0x80) return false;
                bytes[k] = (byte)cont;
                j += 3;
            }
            try
            {
                sb.Append(strict.GetString(bytes));
            }
            catch (DecoderFallbackException)
            {
                return false;
            }
            i = j;
        }
        decoded = sb.ToString();
        return true;
    }

    private static bool TryHexByte(string text, int percentAt, out int value)
    {
        value = 0;
        if (percentAt + 2 >= text.Length) return false;
        var hi = HexValue(text[percentAt + 1]);
        var lo = HexValue(text[percentAt + 2]);
        if (hi < 0 || lo < 0) return false;
        value = hi * 16 + lo;
        return true;
    }

    private static int HexValue(char c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'a' and <= 'f' => c - 'a' + 10,
        >= 'A' and <= 'F' => c - 'A' + 10,
        _ => -1,
    };

    internal static string Invariant(long value) => value.ToString(CultureInfo.InvariantCulture);
}
