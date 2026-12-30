using System.Globalization;
using System.Text;

namespace Qodalis.Server.Plugin.FileSystem;

/// <summary>
/// String functions that give what JavaScript's <c>trim()</c> and <c>toLowerCase()</c> give, so that the servers agree on a search text or a name key.
/// .NET's <c>Trim</c> also removes U+0085 (JavaScript does not) and keeps U+FEFF (JavaScript removes it); <c>ToLowerInvariant</c> maps one UTF-16 unit to one and so
/// misses the two special cases of the default case conversion: a capital sigma at the end of a word becomes <c>ς</c>, and <c>İ</c> (U+0130) becomes <c>i̇</c> (two units).
/// </summary>
public static class JsText
{
    /// <summary>The characters JavaScript's <c>trim</c> removes: white space and line terminators.</summary>
    public static bool IsWhitespace(char c) =>
        c is '\t' or '\n' or '\v' or '\f' or '\r' or ' ' or '\u00A0' or '\u1680' or '\u2028' or '\u2029' or '\u202F' or '\u205F' or '\u3000' or '\uFEFF'
        || (c >= '\u2000' && c <= '\u200A');

    /// <summary>JavaScript's <c>String.prototype.trim</c>.</summary>
    public static string Trim(string s)
    {
        var start = 0;
        var end = s.Length;
        while (start < end && IsWhitespace(s[start])) start++;
        while (end > start && IsWhitespace(s[end - 1])) end--;
        return s[start..end];
    }

    /// <summary>JavaScript's <c>!s.trim()</c> (also true for <c>null</c>).</summary>
    public static bool IsBlank(string? s) => s == null || Trim(s).Length == 0;

    /// <summary>JavaScript's <c>String.prototype.toLowerCase</c>: the Unicode default lower-casing with the final sigma rule and <c>İ</c>.</summary>
    public static string Lower(string s)
    {
        var lower = s.ToLowerInvariant();
        if (s.IndexOfAny(['\u03A3', '\u0130']) < 0) return lower;
        var builder = new StringBuilder(lower.Length + 2);
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] == '\u0130') builder.Append("i\u0307");
            else if (s[i] == '\u03A3') builder.Append(IsFinalSigma(s, i) ? '\u03C2' : '\u03C3');
            else builder.Append(lower[i]);
        }
        return builder.ToString();
    }

    // Final_Sigma: a cased letter before (case-ignorable characters skipped), none after
    private static bool IsFinalSigma(string s, int index)
    {
        var before = false;
        for (var i = index - 1; i >= 0; i--)
        {
            var rune = RuneEndingAt(s, i);
            if (IsCaseIgnorable(rune)) { i -= rune.Utf16SequenceLength - 1; continue; }
            before = IsCased(rune);
            break;
        }
        if (!before) return false;
        for (var i = index + 1; i < s.Length;)
        {
            if (!Rune.TryGetRuneAt(s, i, out var rune)) return true;
            if (IsCaseIgnorable(rune)) { i += rune.Utf16SequenceLength; continue; }
            return !IsCased(rune);
        }
        return true;
    }

    private static Rune RuneEndingAt(string s, int i) =>
        char.IsLowSurrogate(s[i]) && i > 0 && char.IsHighSurrogate(s[i - 1]) ? new Rune(s[i - 1], s[i]) : char.IsSurrogate(s[i]) ? Rune.ReplacementChar : new Rune(s[i]);

    private static bool IsCased(Rune r) => Rune.GetUnicodeCategory(r) is UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or UnicodeCategory.TitlecaseLetter;

    private static bool IsCaseIgnorable(Rune r) =>
        Rune.GetUnicodeCategory(r) is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or UnicodeCategory.Format or UnicodeCategory.ModifierLetter or UnicodeCategory.ModifierSymbol
        || r.Value is '\'' or '.' or ':' or '^' or '`' or '\u00A8' or '\u00AD' or '\u00B4' or '\u00B7' or '\u2018' or '\u2019' or '\u2024' or '\u2027' or '\u0387' or '\u055F' or '\uFE13' or '\uFE52' or '\uFE55' or '\uFF07' or '\uFF0E' or '\uFF1A';
}
