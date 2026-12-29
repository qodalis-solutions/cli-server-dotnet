using System.Text.RegularExpressions;
using Qodalis.Server.Abstractions.Helpers;

namespace Qodalis.Server.Plugin.Tasks;

/// <summary>
/// The words of a <c>todo</c> command line, read the way the commands mean them. The server's own parser stores one value per flag and takes the word after
/// <c>-l</c> for it, so <c>edit RB-1 "New title" -l +ui -bug</c> would lose <c>-bug</c>. The commands read the line itself with this: shell words, flags by name
/// or short form, a flag that holds a list (<c>-l</c>, <c>-a</c>) and signs.
/// </summary>
/// <param name="Values">Flags that take one value, by long name.</param>
/// <param name="Lists">Flags that hold a list: <c>-l bug -l ui</c>, <c>-l bug,ui</c>, <c>-l +ui -bug</c>.</param>
/// <param name="Bools">Flags without a value.</param>
/// <param name="Short">Short forms: <c>l</c> is <c>label</c>.</param>
public sealed record LineSpec(IReadOnlyList<string> Values, IReadOnlyList<string> Lists, IReadOnlyList<string> Bools, IReadOnlyDictionary<string, string> Short);

/// <summary>What a line said.</summary>
public sealed class ParsedLine
{
    public List<string> Positionals { get; } = [];
    public Dictionary<string, string> Values { get; } = [];
    public Dictionary<string, List<string>> Lists { get; } = [];
    public HashSet<string> Bools { get; } = [];

    /// <summary>Flags the line had that the command does not know.</summary>
    public List<string> Unknown { get; } = [];
}

/// <summary>A signed list value: <c>+ui</c> adds, <c>-bug</c> removes, <c>ui</c> adds.</summary>
public sealed record Signed(List<string> Add, List<string> Remove);

public static class TasksLine
{
    private static readonly Regex Long = new(@"\A--([A-Za-z][A-Za-z0-9_-]*)(?:=([\s\S]*))?\z", RegexOptions.CultureInvariant);
    private static readonly Regex Short = new(@"\A-([A-Za-z])\z", RegexOptions.CultureInvariant);

    /// <summary>A word that is a signed list value (<c>+ui</c>, <c>-bug</c>, <c>-@ann</c>), as opposed to a flag.</summary>
    private static readonly Regex SignedWord = new(@"\A[+-][^\s-]", RegexOptions.CultureInvariant);

    /// <summary>The words after the sub-command in the raw line: the first word that is the sub-command (or one of its names) after the command word.</summary>
    public static List<string> WordsAfter(string? rawCommand, IReadOnlyList<string> names)
    {
        var words = QdValueHelpers.SplitShellWords(rawCommand ?? "");
        var at = -1;
        for (var i = 1; i < words.Count && at < 0; i++)
            if (names.Any(n => string.Equals(n, words[i], StringComparison.OrdinalIgnoreCase))) at = i;
        return at < 0 ? [] : words.Skip(at + 1).ToList();
    }

    public static ParsedLine Parse(IReadOnlyList<string> words, LineSpec spec)
    {
        var output = new ParsedLine();
        bool IsShortFlag(string w) => Short.Match(w) is { Success: true } m && spec.Short.ContainsKey(m.Groups[1].Value);
        bool Stops(string w) => w == "--" || Long.IsMatch(w) || IsShortFlag(w);
        (string Name, string? Inline)? FlagOf(string word)
        {
            if (Long.Match(word) is { Success: true } l) return (l.Groups[1].Value.ToLowerInvariant(), l.Groups[2].Success ? l.Groups[2].Value : null);
            if (Short.Match(word) is { Success: true } s && spec.Short.TryGetValue(s.Groups[1].Value, out var name)) return (name, null);
            return null;
        }
        for (var i = 0; i < words.Count; i++)
        {
            var word = words[i];
            if (word == "--")
            {
                output.Positionals.AddRange(words.Skip(i + 1));
                break;
            }
            if (FlagOf(word) is not { } flag)
            {
                // A word, or a short flag that is not ours (`-x`: a title may start with a dash)
                output.Positionals.Add(word);
                continue;
            }
            var (name, inline) = flag;
            if (spec.Bools.Contains(name)) output.Bools.Add(name);
            else if (spec.Lists.Contains(name))
            {
                if (!output.Lists.TryGetValue(name, out var list)) output.Lists[name] = list = [];
                if (inline != null) list.Add(inline);
                else if (i + 1 < words.Count && !Stops(words[i + 1]))
                {
                    list.Add(words[++i]);
                    // More values only when they are signed: `-l +ui -bug`
                    while (i + 1 < words.Count && SignedWord.IsMatch(words[i + 1]) && !Stops(words[i + 1])) list.Add(words[++i]);
                }
            }
            else if (spec.Values.Contains(name))
            {
                if (inline != null) output.Values[name] = inline;
                else if (i + 1 < words.Count && !Stops(words[i + 1])) output.Values[name] = words[++i];
                else output.Values[name] = "";
            }
            else output.Unknown.Add($"--{name}");
        }
        return output;
    }

    /// <summary>The values of a list flag split at commas and cleaned.</summary>
    public static List<string> SplitList(IEnumerable<string>? list) =>
        [.. (list ?? []).SelectMany(v => v.Split(',')).Select(v => v.Trim()).Where(v => v.Length > 0)];

    /// <summary>Splits signed values into what to add and what to remove: <c>+ui -bug x</c> adds <c>ui</c> and <c>x</c>, removes <c>bug</c>. The <c>@</c> of a person is dropped.</summary>
    public static Signed SignedOf(IEnumerable<string>? list, bool person = false)
    {
        var output = new Signed([], []);
        foreach (var raw in SplitList(list))
        {
            var minus = raw[0] == '-';
            var name = raw[0] is '+' or '-' ? raw[1..] : raw;
            if (person && name.StartsWith('@')) name = name[1..];
            if (name.Length == 0) continue;
            (minus ? output.Remove : output.Add).Add(name);
        }
        return output;
    }
}
