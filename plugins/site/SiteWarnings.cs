using System.Text;

namespace Qodalis.Server.Plugin.Site;

/// <summary>
/// The warnings of a site build. The engine's <c>buildSite(bundle).warnings</c> (everything the renderer skipped: <c>page_too_large</c>,
/// <c>repeated_form_part</c>, an unknown header part falling back to the built-in one, ...) come out of rendering, which the .NET plugin never runs
/// (a build is made by the Console or <c>site-engine publish</c> and uploaded), so <c>vectors/warnings.json</c> cannot be reproduced here; a server stores
/// the warnings the client sends, cleaned by <see cref="Clean"/>.
/// </summary>
public static class SiteWarnings
{
    public const int MaxLines = 100;
    public const int MaxCodePoints = 500;

    private static bool IsControl(char c) => c <= '\u001f' || (c >= '\u007f' && c <= '\u009f');

    /// <summary>
    /// The warnings as they are stored: control characters (C0, C1 and DEL, NUL and line feeds included) removed, each text cut to 500 code points (never in the
    /// middle of a pair), at most 100 lines; with more, the first 99 are kept and one last line <c>… and N more</c> says how many were left out (N = total - 99).
    /// Plain text, never markup.
    /// </summary>
    public static List<string> Clean(IEnumerable<string> warnings)
    {
        var cut = new List<string>();
        foreach (var w in warnings)
        {
            var sb = new StringBuilder(w.Length);
            foreach (var c in w) if (!IsControl(c)) sb.Append(c);
            var clean = sb.ToString();
            if (SiteDocuments.CodePointLength(clean) > MaxCodePoints)
            {
                var n = 0;
                var i = 0;
                while (i < clean.Length && n < MaxCodePoints)
                {
                    i += char.IsHighSurrogate(clean[i]) && i + 1 < clean.Length && char.IsLowSurrogate(clean[i + 1]) ? 2 : 1;
                    n++;
                }
                clean = clean[..i];
            }
            cut.Add(clean);
        }
        if (cut.Count <= MaxLines) return cut;
        var kept = cut.Take(MaxLines - 1).ToList();
        kept.Add($"\u2026 and {cut.Count - (MaxLines - 1)} more");
        return kept;
    }
}
