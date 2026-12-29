using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Qodalis.Server.Plugin.Content;

/// <summary>Slugs: lowercase <c>[a-z0-9-]</c>, 1..200 characters, made from a title with accents folded away.</summary>
public static partial class ContentSlugs
{
    public const int MaxLength = 200;

    [GeneratedRegex("^[a-z0-9-]{1,200}$")]
    private static partial Regex ValidPattern();

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex Separators();

    public static bool IsValid(string? slug) => slug != null && ValidPattern().IsMatch(slug);

    /// <summary>
    /// The slug of <paramref name="text"/>: ASCII-folded (<c>ț</c> → <c>t</c>, <c>ä</c> → <c>a</c>, <c>ß</c> → <c>ss</c>),
    /// lowercase, anything else a single <c>-</c>, trimmed and cut at 200. Empty when nothing is left.
    /// </summary>
    public static string Slugify(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var builder = new StringBuilder(text.Length);
        foreach (var c in text.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            builder.Append(c switch
            {
                'ß' => "ss", 'æ' or 'Æ' => "ae", 'œ' or 'Œ' => "oe", 'ø' or 'Ø' => "o", 'đ' or 'Đ' => "d", 'ł' or 'Ł' => "l", 'ð' or 'Ð' => "d", 'þ' or 'Þ' => "th", 'ı' => "i",
                _ => c.ToString(),
            });
        }
        var slug = Separators().Replace(builder.ToString().ToLowerInvariant(), "-").Trim('-');
        if (slug.Length > MaxLength) slug = slug[..MaxLength].TrimEnd('-');
        return slug;
    }

    /// <summary>The first of <paramref name="baseSlug"/>, <c>-2</c>, <c>-3</c>, … that <paramref name="taken"/> does not refuse.</summary>
    public static async Task<string> UniqueAsync(string baseSlug, Func<string, Task<bool>> taken)
    {
        var slug = baseSlug;
        for (var n = 2; await taken(slug); n++)
        {
            var suffix = $"-{n}";
            slug = (baseSlug.Length + suffix.Length > MaxLength ? baseSlug[..(MaxLength - suffix.Length)].TrimEnd('-') : baseSlug) + suffix;
        }
        return slug;
    }
}
