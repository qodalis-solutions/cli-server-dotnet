using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Qodalis.Server.Expressions;

/// <summary>
/// Command lines as templates (contract section 22.3): the line is split into words before any value goes in, so a value never adds a word, and a word that is one value alone
/// cannot be a flag.
/// </summary>
public static partial class FlowExpression
{
    /// <summary>Stands for one rendered expression in the skeleton of a command line.</summary>
    private const char CommandMark = '\u0001';

    public const string CommandFlagMessage = "a value cannot be a flag: write the flag in the line itself, and give the value as its own word";

    [GeneratedRegex(@"^-?\d+(\.\d+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex NumberText();

    [GeneratedRegex(@"^[^\s""'\\=|&;<>()$`*?#~-][^\s""'\\=|&;<>()$`*?#~]*$", RegexOptions.CultureInvariant)]
    private static partial Regex PlainWord();

    /// <summary>Index of the quote closing the one at <paramref name="start"/>, or -1 (in double quotes <c>\"</c> and <c>\\</c> are escapes).</summary>
    private static int ClosingQuote(string text, int start)
    {
        var quote = text[start];
        for (var i = start + 1; i < text.Length; i++)
        {
            if (quote == '"' && text[i] == '\\' && i + 1 < text.Length && (text[i + 1] == '"' || text[i + 1] == '\\')) i++;
            else if (text[i] == quote) return i;
        }
        return -1;
    }

    /// <summary>The words of a skeleton split like a shell: each with its raw text (quotes included) and its unquoted text (marks kept).</summary>
    private static List<(string Raw, string Text)> CommandWords(string skeleton)
    {
        var words = new List<(string, string)>();
        var current = new StringBuilder();
        var start = -1;
        for (var i = 0; i < skeleton.Length; i++)
        {
            var ch = skeleton[i];
            if (ch == '\\' && i + 1 < skeleton.Length)
            {
                if (start < 0) start = i;
                current.Append(skeleton[++i]);
                continue;
            }
            var end = ch is '"' or '\'' ? ClosingQuote(skeleton, i) : -1;
            if (end != -1)
            {
                if (start < 0) start = i;
                var inner = skeleton.Substring(i + 1, end - i - 1);
                current.Append(ch == '"' ? Regex.Replace(inner, @"\\([""\\])", "$1") : inner);
                i = end;
            }
            else if (char.IsWhiteSpace(ch))
            {
                if (start >= 0) words.Add((skeleton[start..i], current.ToString()));
                current.Clear();
                start = -1;
            }
            else
            {
                if (start < 0) start = i;
                current.Append(ch);
            }
        }
        if (start >= 0) words.Add((skeleton[start..], current.ToString()));
        return words;
    }

    /// <summary>Quotes a word for a command line so a shell-like reader gives it back unchanged: as is when plain, else in double quotes, single quotes, or double quotes with escapes.</summary>
    public static string QuoteShellWord(string value)
    {
        if (PlainWord().IsMatch(value)) return value;
        if (!value.Contains('"')) return "\"" + value.Replace("\\", "\\\\") + "\"";
        if (!value.Contains('\'')) return "'" + value + "'";
        return "\"" + Regex.Replace(value, @"[\\""]", "\\$&") + "\"";
    }

    /// <summary>
    /// Renders a command line (a field with <c>format: command</c>): split into words first, each rendered value put inside its word. A word that is one value alone and renders to text
    /// starting with <c>-</c> that is not a number would add a flag: that throws. A word that is one value alone and renders to nothing is left out.
    /// </summary>
    public static string RenderCommandTemplate(string template, JsonNode? context, FlowEvalOptions? options = null)
    {
        if (!template.Contains("{{", StringComparison.Ordinal) && !template.Contains('\\')) return template;
        var parsed = ParseTemplate(template, options?.Cache);
        var skeleton = new StringBuilder();
        var values = new List<string>();
        foreach (var (text, node) in parsed.Parts)
        {
            if (text != null)
            {
                if (text.Contains(CommandMark)) throw new FormatException("the command contains a control character");
                skeleton.Append(text);
            }
            else
            {
                skeleton.Append(CommandMark);
                values.Add(ToText(Evaluate(node!, context, options)));
            }
        }
        if (values.Count == 0) return skeleton.ToString();
        var next = 0;
        var output = new List<string>();
        foreach (var (raw, wordText) in CommandWords(skeleton.ToString()))
        {
            var parts = wordText.Split(CommandMark);
            if (parts.Length == 1)
            {
                output.Add(raw);
                continue;
            }
            var text = new StringBuilder(parts[0]);
            var given = new List<string>();
            for (var i = 1; i < parts.Length; i++)
            {
                var value = next < values.Count ? values[next++] : "";
                given.Add(value);
                text.Append(value).Append(parts[i]);
            }
            var sole = parts.Length == 2 && parts.All(p => p.Length == 0);
            if (sole && given[0].Length == 0) continue;
            if (sole && given[0].StartsWith('-') && !NumberText().IsMatch(given[0])) throw new FormatException(CommandFlagMessage);
            var quoted = QuoteShellWord(text.ToString());
            output.Add(quoted.Length == 0 ? "\"\"" : quoted);
        }
        return string.Join(' ', output);
    }
}
