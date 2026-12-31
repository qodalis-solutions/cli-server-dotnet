using System.Globalization;
using System.Text.RegularExpressions;

namespace Qodalis.Server.Plugin.Site;

/// <summary>
/// The one decoder of numeric character references (<c>&amp;#106;</c>, <c>&amp;#x6A;</c>) for every check of the site plugin, as browsers and the
/// engine (<c>parseInt</c>) read them: leading zeros are dropped, any number of digits, decimal and hex (<c>x</c> or <c>X</c>, either case of the digits);
/// a value that is 0, above U+10FFFF or a surrogate is U+FFFD. A number too long for any code point is just "too big", never an overflow.
/// </summary>
internal static class SiteCharRefs
{
    /// <summary>The value of the digits of a numeric reference (without <c>&amp;#</c>, <c>x</c> and <c>;</c>), saturated at <see cref="long.MaxValue"/>; the digits must be valid for the base.</summary>
    public static long ValueOf(string digits, bool hex)
    {
        var trimmed = digits.TrimStart('0');
        if (trimmed.Length == 0) return 0;
        // 16 hex digits or 19 decimal digits can overflow a long; anything this long is far above U+10FFFF
        if (trimmed.Length > (hex ? 15 : 18)) return long.MaxValue;
        return long.Parse(trimmed, hex ? NumberStyles.AllowHexSpecifier : NumberStyles.None, CultureInfo.InvariantCulture);
    }

    /// <summary>True when the code point is one a browser keeps (not 0, not above U+10FFFF, not a surrogate).</summary>
    public static bool IsScalar(long cp) => cp != 0 && cp <= 0x10ffff && !(cp >= 0xd800 && cp <= 0xdfff);

    /// <summary>The text of a numeric reference as a browser decodes it: the character, or U+FFFD for 0, a surrogate or a value above U+10FFFF.</summary>
    public static string Decode(string digits, bool hex)
    {
        var cp = ValueOf(digits, hex);
        return IsScalar(cp) ? char.ConvertFromUtf32((int)cp) : "\uFFFD";
    }

    /// <summary>The five references of the basic set (amp, lt, gt, quot, apos), the only named ones the address scan and the SVG check read; null for any other name.</summary>
    public static string? Basic(string name) => name switch { "amp" => "&", "lt" => "<", "gt" => ">", "quot" => "\"", "apos" => "'", _ => null };

    private static readonly Regex BasicRef = new(@"&(amp|lt|gt|quot|apos|#39);", RegexOptions.CultureInvariant);

    /// <summary>A value as the engine wrote it: the references it writes (amp, lt, gt, quot, apos, #39) decoded in one pass, so <c>&amp;amp;quot;</c> is <c>&amp;quot;</c> and not a quote.</summary>
    public static string DecodeWritten(string v) => BasicRef.Replace(v, m => Basic(m.Groups[1].Value) ?? "'");
}
