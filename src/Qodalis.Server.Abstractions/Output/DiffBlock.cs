using Qodalis.Server.Abstractions.Secrets;
using Qodalis.Server.Models;

namespace Qodalis.Server.Abstractions.Output;

/// <summary>
/// The diff output block of two texts, for the dry run (preview) of a tool that saves something. The same text as the Node <c>diffBlock</c> for the same
/// input (unified lines, three lines of context, <c>@@</c> between far-apart changes).
/// </summary>
public static class DiffBlock
{
    /// <summary>Lines of unchanged text kept around a change.</summary>
    private const int Context = 3;

    /// <summary>Above this many lines on each side the texts are shown as replaced as a whole (the line comparison is quadratic: 2000 x 2000 cells at most).</summary>
    public const int MaxLines = 2000;

    private static List<string> LinesOf(string text)
    {
        if (text.Length == 0) return [];
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').ToList();
        if (lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        return lines;
    }

    /// <summary>The line edits turning <paramref name="a"/> into <paramref name="b"/> (longest common subsequence): <c>(op, line)</c> with op <c>' '</c>, <c>'-'</c> or <c>'+'</c>.</summary>
    private static List<(char Op, string Line)> Edits(List<string> a, List<string> b)
    {
        var edits = new List<(char, string)>();
        if (a.Count > MaxLines || b.Count > MaxLines)
        {
            edits.AddRange(a.Select(line => ('-', line)));
            edits.AddRange(b.Select(line => ('+', line)));
            return edits;
        }
        // One flat table of (a.Count + 1) x (b.Count + 1) lengths: about 16 MB at the cap, built in a few milliseconds
        var width = b.Count + 1;
        var table = new int[(a.Count + 1) * width];
        for (var i = a.Count - 1; i >= 0; i--)
        {
            for (var j = b.Count - 1; j >= 0; j--)
                table[i * width + j] = a[i] == b[j] ? table[(i + 1) * width + j + 1] + 1 : Math.Max(table[(i + 1) * width + j], table[i * width + j + 1]);
        }
        int x = 0, y = 0;
        while (x < a.Count && y < b.Count)
        {
            if (a[x] == b[y])
            {
                edits.Add((' ', a[x++]));
                y++;
            }
            else if (table[(x + 1) * width + y] >= table[x * width + y + 1]) edits.Add(('-', a[x++]));
            else edits.Add(('+', b[y++]));
        }
        while (x < a.Count) edits.Add(('-', a[x++]));
        while (y < b.Count) edits.Add(('+', b[y++]));
        return edits;
    }

    /// <summary>
    /// A diff block of <paramref name="before"/> against <paramref name="after"/>: unified text (<c>' '</c> kept, <c>-</c> removed, <c>+</c> added, <c>@@</c> between
    /// far-apart changes, three lines of context). A value the server must never print (a registered secret) is masked on both sides, so a diff of text that holds
    /// <c>secret://</c> references shows the references and one that holds a resolved value shows the mask. <paramref name="language"/> names what the texts are
    /// (<c>yaml</c>, <c>json</c>); it is the block's title. Equal texts give <c>(no changes)</c>.
    /// </summary>
    public static DiffOutput Of(string before, string after, string language)
    {
        var all = Edits(LinesOf(QdSecretRedaction.Redact(before)), LinesOf(QdSecretRedaction.Redact(after)));
        var keep = new HashSet<int>();
        for (var i = 0; i < all.Count; i++)
        {
            if (all[i].Op == ' ') continue;
            for (var k = Math.Max(0, i - Context); k <= Math.Min(all.Count - 1, i + Context); k++) keep.Add(k);
        }
        if (keep.Count == 0) return new DiffOutput { Value = "(no changes)", Title = language };
        var lines = new List<string>();
        var previous = -2;
        for (var i = 0; i < all.Count; i++)
        {
            if (!keep.Contains(i)) continue;
            if (i != previous + 1 && previous != -2) lines.Add("@@");
            lines.Add($"{all[i].Op}{all[i].Line}");
            previous = i;
        }
        return new DiffOutput { Value = string.Join('\n', lines), Title = language };
    }
}
