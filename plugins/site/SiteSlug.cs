using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Qodalis.Server.Plugin.Site;

/// <summary>Slugs of page titles (the Node plugin's <c>slug.ts</c>).</summary>
public static class SiteSlug
{
    private static readonly Dictionary<char, string> Folds = new()
    {
        ['ß'] = "ss", ['æ'] = "ae", ['Æ'] = "ae", ['œ'] = "oe", ['Œ'] = "oe", ['ø'] = "o", ['Ø'] = "o", ['đ'] = "d", ['Đ'] = "d",
        ['ł'] = "l", ['Ł'] = "l", ['ħ'] = "h", ['ı'] = "i", ['þ'] = "th",
    };

    private static readonly Regex NotSlug = new("[^a-z0-9]+", RegexOptions.Compiled);

    /// <summary><c>^[a-z0-9-]{1,100}$</c>.</summary>
    public static bool IsValid(string slug)
    {
        if (slug.Length is 0 or > 100) return false;
        foreach (var c in slug) if (!(c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-')) return false;
        return true;
    }

    /// <summary>A slug from text: ASCII-folded (<c>ț</c> to <c>t</c>, <c>ä</c> to <c>a</c>), lowercase, <c>[a-z0-9-]</c>, at most 100 characters. Empty when nothing is usable.</summary>
    public static string Slugify(string text)
    {
        var folded = new StringBuilder(text.Length);
        foreach (var c in text) folded.Append(Folds.TryGetValue(c, out var f) ? f : c.ToString());
        var decomposed = folded.ToString().Normalize(NormalizationForm.FormKD);
        var plain = new StringBuilder(decomposed.Length);
        foreach (var c in decomposed) if (c < '\u0300' || c > '\u036f') plain.Append(c);
        var slug = NotSlug.Replace(plain.ToString().ToLowerInvariant(), "-").Trim('-');
        if (slug.Length > 100) slug = slug[..100];
        return slug.TrimEnd('-');
    }

    /// <summary><c>base</c>, <c>base-2</c>, <c>base-3</c>, ... the first one <paramref name="taken"/> does not refuse (a number is added within the 100 characters).</summary>
    public static string Unique(string baseSlug, Func<string, bool> taken)
    {
        var root = (baseSlug.Length > 100 ? baseSlug[..100] : baseSlug).TrimEnd('-');
        if (root == "") root = "page";
        var slug = root;
        for (var n = 2; taken(slug); n++)
        {
            var suffix = $"-{n.ToString(CultureInfo.InvariantCulture)}";
            var head = root.Length > 100 - suffix.Length ? root[..(100 - suffix.Length)] : root;
            slug = head.TrimEnd('-') + suffix;
        }
        return slug;
    }
}
